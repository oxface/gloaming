using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Transactions;
using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// Scoped. It sets the tenant on each transaction that EF starts, and on each connection that
// EF opens under RlsScope.TransactionOrConnection, and then requires that transaction or
// connection session for protected commands. A context that adopts another context's
// transaction is bound to that one owner lifetime (RlsTransactionLifetimes), so that it is
// refused afterwards even if Npgsql reuses the DbTransaction object.
internal sealed class PostgresTenantInterceptor<TContext>(IServiceProvider provider, RlsScope scope)
    : DbTransactionInterceptor,
        IDbConnectionInterceptor,
        IDbCommandInterceptor,
        IDisposable
    where TContext : DbContext
{
    private readonly ConditionalWeakTable<DbConnection, string> _sessions = new();

    // Adopting context -> the EF transaction id EF gave the adopted wrapper and the owner
    // lifetime it joined. Replaced only by a later successful adoption.
    private readonly ConditionalWeakTable<DbContext, Adoption> _adopted = new();

    // The lifetime that each context of this scope began last, because RlsTransactionLifetimes holds
    // it weakly. The key is the owner's EF connection, so the lifetime goes with the context. The
    // native object as the key would keep the context for as long as the physical connection.
    private readonly ConditionalWeakTable<IRelationalConnection, RlsTransactionLifetime> _began =
        new();

    // The last connection string that passed RequireResetOnClose in this operation scope.
    private string? _resetOnClose;

    private sealed record Adoption(Guid TransactionId, RlsTransactionLifetime Lifetime);

    // A connection that outlives the scope must not keep the interceptor or its provider alive.
    public void Dispose()
    {
        foreach (var (connection, _) in _sessions)
            connection.StateChange -= Ended;

        _sessions.Clear();
    }

    public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (SessionSetting(eventData.Context) is not { } setting)
            return;

        try
        {
            using var command = SessionSetup(eventData.Context, connection, setting);
            Record(connection, command.ExecuteScalar());
        }
        catch
        {
            // EF has not counted this open yet; close it so the context cannot reuse an
            // unverified session. Reset-on-close clears anything the failed setup changed.
            connection.Close();
            throw;
        }
    }

    public async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        if (SessionSetting(eventData.Context) is not { } setting)
            return;

        try
        {
            await using var command = SessionSetup(eventData.Context, connection, setting);
            Record(
                connection,
                await DriverCallCancellation.ExecuteScalarAsync(command, cancellationToken)
            );
        }
        catch
        {
            await connection.CloseAsync();
            throw;
        }
    }

    public override DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result
    )
    {
        try
        {
            string? setting = Setting(eventData.Context);
            if (setting is null)
                return result;

            using var command = Setup(eventData.Context, connection, result, setting);
            Verify(command.ExecuteScalar());
            Began(eventData, result, setting);
            return result;
        }
        catch
        {
            // EF has not yet published CurrentTransaction, so the caller cannot dispose it.
            // Disposing the newly started transaction rolls back a failed or cancelled setup.
            result.Dispose();
            throw;
        }
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            string? setting = Setting(eventData.Context);
            if (setting is null)
                return result;

            await using var command = Setup(eventData.Context, connection, result, setting);
            Verify(await DriverCallCancellation.ExecuteScalarAsync(command, cancellationToken));
            Began(eventData, result, setting);
            return result;
        }
        catch
        {
            await result.DisposeAsync();
            throw;
        }
    }

    // EF publishes the adopted transaction only if this returns. A rejection or a failed check
    // leaves the transaction to its owner, which rolls it back or continues; it is never disposed.
    public override DbTransaction TransactionUsed(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result
    )
    {
        if (Setting(eventData.Context) is not { } setting)
            return result;

        var lifetime = Adoptable(eventData.Context, connection, result, setting);
        using var command = AdoptionCheck(connection, result, setting, lifetime.Tenant);
        VerifyAdoption(command.ExecuteScalar());

        _adopted.AddOrUpdate(eventData.Context!, new(eventData.TransactionId, lifetime));
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionUsedAsync(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default
    )
    {
        if (Setting(eventData.Context) is not { } setting)
            return result;

        var lifetime = Adoptable(eventData.Context, connection, result, setting);
        await using var command = AdoptionCheck(connection, result, setting, lifetime.Tenant);
        VerifyAdoption(await DriverCallCancellation.ExecuteScalarAsync(command, cancellationToken));

        _adopted.AddOrUpdate(eventData.Context!, new(eventData.TransactionId, lifetime));
        return result;
    }

    // Only the owner ends the transaction: its EF connection then drops it, which the lifetime
    // check observes. An adopting context's commit or rollback would end the DbTransaction behind
    // the owner's back, so both are rejected before EF touches it. Ending it any other way,
    // including through a context that selects no table, is unsupported.
    public override InterceptionResult TransactionCommitting(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        RejectForeignEnding(eventData);

        return result;
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        RejectForeignEnding(eventData);

        return ValueTask.FromResult(result);
    }

    public override InterceptionResult TransactionRollingBack(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        RejectForeignEnding(eventData);

        return result;
    }

    public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        RejectForeignEnding(eventData);

        return ValueTask.FromResult(result);
    }

    // An adopting context may use savepoints only within the lifetime it joined.
    public override InterceptionResult CreatingSavepoint(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        RequireJoined(eventData, transaction);

        return result;
    }

    public override ValueTask<InterceptionResult> CreatingSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        RequireJoined(eventData, transaction);

        return ValueTask.FromResult(result);
    }

    public override InterceptionResult RollingBackToSavepoint(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        RequireJoined(eventData, transaction);

        return result;
    }

    public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        RequireJoined(eventData, transaction);

        return ValueTask.FromResult(result);
    }

    public override InterceptionResult ReleasingSavepoint(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        RequireJoined(eventData, transaction);

        return result;
    }

    public override ValueTask<InterceptionResult> ReleasingSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        RequireJoined(eventData, transaction);

        return ValueTask.FromResult(result);
    }

    // Commit or rollback by the owner ends the recorded lifetime.
    public override void TransactionCommitted(
        DbTransaction transaction,
        TransactionEndEventData eventData
    ) => Ended(eventData, transaction);

    public override Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        Ended(eventData, transaction);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(
        DbTransaction transaction,
        TransactionEndEventData eventData
    ) => Ended(eventData, transaction);

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        Ended(eventData, transaction);
        return Task.CompletedTask;
    }

    // A failed commit or rollback leaves the outcome unknown, so the lifetime ends there too.
    // EF reports a rejected commit or rollback here too, so only the owner's ends the lifetime.
    public override void TransactionFailed(
        DbTransaction transaction,
        TransactionErrorEventData eventData
    )
    {
        if (eventData.Action is "Commit" or "Rollback")
            Ended(eventData, transaction);
    }

    public override Task TransactionFailedAsync(
        DbTransaction transaction,
        TransactionErrorEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        TransactionFailed(transaction, eventData);
        return Task.CompletedTask;
    }

    internal void ValidateSave(TContext context)
    {
        Check(context);

        if (TenantRlsMetadata.SavedKeys(context.Model) is { Count: > 0 } keys)
            RlsSavedKeys.Validate(context, keys, Tenant);
    }

    private static string? Setting(DbContext? context) =>
        context is TContext database
            ? TenantRlsMetadata.Setting(database.Model)
            : throw new InvalidOperationException("Use context-specific PostgreSQL RLS options.");

    private string? SessionSetting(DbContext? context) =>
        scope == RlsScope.TransactionOrConnection ? Setting(context) : null;

    private string Tenant =>
        provider.GetRequiredService<ITenantContextAccessor>().Current.RequireTenant().Value;

    // True only for the open lifetime of a connection this interceptor initialized for the tenant.
    private bool IsSession(DbContext? context, DbConnection connection, string tenant) =>
        !InSystemTransaction(context)
        && connection.State == ConnectionState.Open
        && _sessions.TryGetValue(connection, out string? owner)
        && owner == tenant;

    // Saves pass no command and always need the caller's transaction. Commands may instead use
    // the context's own connection session when no transaction is current.
    private void Check(DbContext? context, DbCommand? command = null)
    {
        if (Setting(context) is not { } setting)
            return;

        string tenant = Tenant;
        var connection = context!.Database.GetDbConnection();
        var wrapper = context.Database.CurrentTransaction;
        var current = wrapper?.GetDbTransaction();
        if (
            command is not null
            && current is null
            && command.Transaction is null
            && ReferenceEquals(command.Connection, connection)
            && IsSession(context, connection, tenant)
        )
            return;

        if (wrapper is not null)
            RequireJoined(context, wrapper.TransactionId, current!, setting);

        RequireTransaction(context, connection, current);
        if (
            command is not null
            && (
                !ReferenceEquals(command.Connection, current!.Connection)
                || !ReferenceEquals(command.Transaction, current)
            )
        )
            throw new InvalidOperationException(
                "Protected SQL must use the context's owning RLS transaction."
            );
    }

    private DbCommand Setup(
        DbContext? context,
        DbConnection connection,
        DbTransaction transaction,
        string setting
    )
    {
        RequireTransaction(context, connection, transaction);

        string tenant = Tenant;

        // A session this interceptor initialized for the same tenant is the only accepted
        // non-empty baseline; the transaction-local value is still set and verified. Functions
        // and operators are qualified, so same-named objects on the search path can't waive it.
        var command = RlsCommands.Command(
            """
            SELECT CASE
                WHEN COALESCE(pg_catalog.current_setting(@setting, true), '')
                    OPERATOR(pg_catalog.=) ANY (ARRAY['', @session])
                THEN pg_catalog.set_config(@setting, @tenant, true) END
            """,
            connection,
            transaction
        );
        RlsCommands.Parameter(command, "setting", setting);
        RlsCommands.Parameter(command, "tenant", tenant);
        RlsCommands.Parameter(
            command,
            "session",
            IsSession(context, connection, tenant) ? tenant : ""
        );
        return command;
    }

    private DbCommand SessionSetup(DbContext? context, DbConnection connection, string setting)
    {
        if (
            InSystemTransaction(context)
            || connection is not NpgsqlConnection
            || connection.State != ConnectionState.Open
        )
            throw new InvalidOperationException(
                "RLS connection scope needs a native PostgreSQL connection that EF opened; ambient transactions are unsupported."
            );

        RequireResetOnClose(connection);

        var command = RlsCommands.Command(
            """
            SELECT CASE WHEN COALESCE(pg_catalog.current_setting(@setting, true), '')
                    OPERATOR(pg_catalog.=) ''
                THEN pg_catalog.set_config(@setting, @tenant, false) END
            """,
            connection
        );
        RlsCommands.Parameter(command, "setting", setting);
        RlsCommands.Parameter(command, "tenant", Tenant);
        return command;
    }

    private RlsTransactionLifetimes Lifetimes =>
        provider.GetRequiredService<RlsTransactionLifetimes>();

    private void Began(TransactionEndEventData eventData, DbTransaction native, string setting)
    {
        var lifetime = new RlsTransactionLifetime(
            native,
            eventData.TransactionId,
            eventData.Context!.GetService<IRelationalConnection>(),
            setting,
            Tenant
        );
        _began.AddOrUpdate(lifetime.Owner, lifetime);
        Lifetimes.Began(lifetime);
    }

    // Adoption needs an open lifetime that a context of this application, in this scope or another,
    // began and initialized for this setting and this scope's tenant. A transaction that no such
    // owner began, including one begun on an initialized session, has no lifetime and is rejected.
    private RlsTransactionLifetime Adoptable(
        DbContext? context,
        DbConnection connection,
        DbTransaction transaction,
        string setting
    )
    {
        if (Lifetimes.Find(transaction) is not { } lifetime || !IsJoinable(lifetime, setting))
            throw new InvalidOperationException(
                "Adopt only an open RLS transaction that a selected context of this application began for this context's setting and the operation tenant."
            );

        RequireTransaction(context, connection, transaction);

        return lifetime;
    }

    private void Ended(TransactionEventData eventData, DbTransaction transaction)
    {
        if (Lifetimes.Find(transaction) is { } lifetime && IsOwner(lifetime, eventData))
            Lifetimes.Ended(lifetime);
    }

    // The owner is the EF transaction that began the lifetime, on the owner's own EF connection.
    // UseTransaction accepts a caller-chosen transaction id, so the id alone isn't enough.
    private static bool IsOwner(RlsTransactionLifetime lifetime, TransactionEventData eventData) =>
        lifetime.TransactionId == eventData.TransactionId
        && eventData.Context is { } context
        && ReferenceEquals(context.GetService<IRelationalConnection>(), lifetime.Owner);

    // Rejects an adopter bound to a lifetime, even after that lifetime ended. A context without a
    // setting adopts without a check or an adoption record, so it isn't refused here.
    private void RejectForeignEnding(TransactionEventData eventData)
    {
        if (
            eventData.Context is { } context
            && _adopted.TryGetValue(context, out var adoption)
            && adoption.TransactionId == eventData.TransactionId
        )
            throw new InvalidOperationException(
                "An adopting context can't commit or roll back the adopted RLS transaction; its owner ends it."
            );
    }

    private bool IsJoinable(RlsTransactionLifetime lifetime, string setting) =>
        Lifetimes.IsOpen(lifetime) && lifetime.Setting == setting && lifetime.Tenant == Tenant;

    private void RequireJoined(TransactionEventData eventData, DbTransaction transaction)
    {
        if (eventData.Context is { } context && Setting(context) is { } setting)
            RequireJoined(context, eventData.TransactionId, transaction, setting);
    }

    // Applies only to a transaction this context adopted; EF gives each adopted wrapper its own
    // transaction id. The joined lifetime must still be the open one on the same DbTransaction.
    private void RequireJoined(
        DbContext context,
        Guid transactionId,
        DbTransaction transaction,
        string setting
    )
    {
        if (
            _adopted.TryGetValue(context, out var adoption)
            && adoption.TransactionId == transactionId
            && (
                !ReferenceEquals(adoption.Lifetime.Native, transaction)
                || !IsJoinable(adoption.Lifetime, setting)
            )
        )
            throw new InvalidOperationException(
                "The adopted RLS transaction is no longer its owner's open lifetime for this setting and tenant; adopt the owner's open transaction again."
            );
    }

    // Reads only the effective value, which can't tell session from transaction-local. It is a
    // second check: the observed owner lifetime already established the tenant, and this rejects
    // a transaction whose setting was changed or cleared after setup.
    private static DbCommand AdoptionCheck(
        DbConnection connection,
        DbTransaction transaction,
        string setting,
        string tenant
    )
    {
        var command = RlsCommands.Command(
            """
            SELECT pg_catalog.current_setting(@setting, true) COLLATE pg_catalog."C"
                OPERATOR(pg_catalog.=) @tenant
            """,
            connection,
            transaction
        );
        RlsCommands.Parameter(command, "setting", setting);
        RlsCommands.Parameter(command, "tenant", tenant);
        return command;
    }

    private static void VerifyAdoption(object? result)
    {
        if (result is not true)
            throw new InvalidOperationException(
                "An adopted RLS transaction must already carry this context's setting for the operation tenant."
            );
    }

    private void Record(DbConnection connection, object? result)
    {
        Verify(result);

        _sessions.AddOrUpdate(connection, Tenant);
        connection.StateChange -= Ended;
        connection.StateChange += Ended;
    }

    // Any close, including one outside EF, ends the record; reopening needs fresh setup.
    private void Ended(object? sender, StateChangeEventArgs change)
    {
        if (change.CurrentState == ConnectionState.Open || sender is not DbConnection connection)
            return;

        _sessions.Remove(connection);
        connection.StateChange -= Ended;
    }

    private void Verify(object? result)
    {
        if (result is not string actual || actual != Tenant)
            throw new InvalidOperationException(
                "RLS requires an empty tenant baseline and successful tenant setup."
            );
    }

    // Only a session value outlives the lease, so only session setup needs the reset. A
    // transaction-local value ends with its transaction, and Npgsql rolls back an open
    // transaction on close whether or not it resets the session. This runs on every EF open in
    // connection scope, so the last connection string that passed is remembered for the
    // operation scope instead of being parsed each time; any other string is checked again.
    private void RequireResetOnClose(DbConnection connection)
    {
        string connectionString = connection.ConnectionString;
        if (string.Equals(connectionString, _resetOnClose, StringComparison.Ordinal))
            return;

        var options = new NpgsqlConnectionStringBuilder(connectionString);
        if (options.NoResetOnClose)
            throw new InvalidOperationException("Use reset-enabled Npgsql connections.");

        _resetOnClose = connectionString;
    }

    // An explicitly enlisted System.Transactions transaction is not Transaction.Current, but it
    // is one on the connection all the same, so both are rejected alike.
    private static bool InSystemTransaction(DbContext? context) =>
        Transaction.Current is not null || context?.Database.GetEnlistedTransaction() is not null;

    private static void RequireTransaction(
        DbContext? context,
        DbConnection connection,
        DbTransaction? transaction
    )
    {
        if (
            InSystemTransaction(context)
            || connection is not NpgsqlConnection
            || connection.State != ConnectionState.Open
            || transaction is not NpgsqlTransaction
            || !ReferenceEquals(transaction.Connection, connection)
        )
            throw new InvalidOperationException(
                "Begin the owning native PostgreSQL transaction before protected reads or writes; ambient transactions are unsupported."
            );
    }

    public InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        Check(eventData.Context, command);

        return result;
    }

    public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        Check(eventData.Context, command);

        return ValueTask.FromResult(result);
    }

    public InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result
    )
    {
        Check(eventData.Context, command);

        return result;
    }

    public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        Check(eventData.Context, command);

        return ValueTask.FromResult(result);
    }

    public InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result
    )
    {
        Check(eventData.Context, command);

        return result;
    }

    public ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default
    )
    {
        Check(eventData.Context, command);

        return ValueTask.FromResult(result);
    }
}
