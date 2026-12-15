using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Transactions;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// One scoped native interceptor: initialize each EF-started transaction, then require that
// transaction for protected commands. With RlsScope.TransactionOrConnection it also initializes
// each connection EF opens and records that open lifetime's tenant until the connection leaves
// the Open state. That record is the only connection state; there is no lease state machine.
// Every initialized transaction is recorded in the scope's RlsTransactionLifetimes, and its owner
// in the process-wide RlsTransactionOwners, which refuses every other context's commit and
// rollback while that lifetime is open. With
// RlsAdoption.SameSettingAndTenant, an adopted transaction is accepted only while such a record
// is open for the same setting and tenant, and the adopting context stays bound to that one
// record: once the owner's lifetime ends, the adopter's commands and transaction operations are
// rejected even if Npgsql reuses the native object for a new transaction.
// Disposing the operation scope unsubscribes from connections that are still open, so a
// connection that outlives the scope does not keep the interceptor or its provider alive.
internal sealed class PostgresTenantInterceptor<TContext>(IServiceProvider provider)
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
    private (RlsScope Scope, RlsAdoption Adoption)? _selected;

    private sealed record Adoption(Guid TransactionId, RlsTransactionLifetime Lifetime);

    public void Dispose()
    {
        foreach (var (connection, _) in _sessions)
            connection.StateChange -= Ended;

        _sessions.Clear();
    }

    internal void Use(RlsScope scope, RlsAdoption adoption)
    {
        if (_selected is { } selected && selected != (scope, adoption))
            throw new InvalidOperationException(
                "Use one RlsScope and RlsAdoption for a DbContext type within an operation scope."
            );

        _selected = (scope, adoption);
    }

    public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (SessionSetting(eventData.Context) is not { } setting)
            return;

        try
        {
            using var command = SessionSetup(connection, setting);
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
            await using var command = SessionSetup(connection, setting);
            Record(connection, await command.ExecuteScalarAsync(cancellationToken));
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

            using var command = Setup(connection, result, setting);
            Verify(command.ExecuteScalar());
            Began(eventData, result, setting);
            return result;
        }
        catch
        {
            // EF has not yet published CurrentTransaction, so the caller cannot dispose it.
            // Disposing a newly started native transaction rolls back failed/cancelled setup.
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

            await using var command = Setup(connection, result, setting);
            Verify(await command.ExecuteScalarAsync(cancellationToken));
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

        var lifetime = Adoptable(connection, result, setting);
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

        var lifetime = Adoptable(connection, result, setting);
        await using var command = AdoptionCheck(connection, result, setting, lifetime.Tenant);
        VerifyAdoption(await command.ExecuteScalarAsync(cancellationToken));
        _adopted.AddOrUpdate(eventData.Context!, new(eventData.TransactionId, lifetime));
        return result;
    }

    // Only the owner ends the transaction: its EF connection then drops it, which the lifetime
    // check observes. Any other context's commit or rollback would end the native transaction
    // behind the owner's back, so both are rejected before EF touches the native object. That
    // includes a context that carries this interceptor but has no setting, as it adopts freely.
    public override InterceptionResult TransactionCommitting(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        RejectForeignEnding(eventData, transaction);
        return result;
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        RejectForeignEnding(eventData, transaction);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult TransactionRollingBack(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        RejectForeignEnding(eventData, transaction);
        return result;
    }

    public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        RejectForeignEnding(eventData, transaction);
        return ValueTask.FromResult(result);
    }

    // An adopting context may use savepoints only within the lifetime it joined; the owner keeps
    // its unchanged path.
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
        if (Setting(context) is null)
            return;

        if (
            context
                .GetService<IDbContextOptions>()
                .FindExtension<CoreOptionsExtension>()
                ?.Interceptors?.Any(interceptor => ReferenceEquals(interceptor, this)) != true
        )
            throw new InvalidOperationException(
                "Install UseRls for this DbContext's scoped options."
            );

        Check(context);
    }

    private static string? Setting(DbContext? context) =>
        context is TContext database
            ? TenantRowSecurityExtensions.Setting(database.Model)
            : throw new InvalidOperationException("Use context-specific PostgreSQL RLS options.");

    private string? SessionSetting(DbContext? context) =>
        _selected?.Scope == RlsScope.TransactionOrConnection ? Setting(context) : null;

    private string Tenant =>
        provider.GetRequiredService<ITenantContextAccessor>().Current.RequireTenant().Value;

    // True only for the open lifetime of a connection this interceptor initialized for the tenant.
    private bool IsSession(DbConnection connection, string tenant) =>
        Transaction.Current is null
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
            && IsSession(connection, tenant)
        )
            return;

        if (wrapper is not null)
            RequireJoined(context, wrapper.TransactionId, current!, setting);

        RequireTransaction(connection, current);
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

    private NpgsqlCommand Setup(DbConnection connection, DbTransaction transaction, string setting)
    {
        RequireTransaction(connection, transaction);
        RequireResetOnClose(connection);
        string tenant = Tenant;

        // A session this interceptor initialized for the same tenant is the only accepted
        // non-empty baseline; the transaction-local value is still set and verified. Functions
        // and operators are qualified, so same-named objects on the search path can't waive it.
        var command = new NpgsqlCommand(
            """
            SELECT CASE
                WHEN COALESCE(pg_catalog.current_setting(@setting, true), '')
                    OPERATOR(pg_catalog.=) ANY (ARRAY['', @session])
                THEN pg_catalog.set_config(@setting, @tenant, true) END
            """,
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction
        );
        command.Parameters.AddWithValue("setting", setting);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("session", IsSession(connection, tenant) ? tenant : "");
        return command;
    }

    private NpgsqlCommand SessionSetup(DbConnection connection, string setting)
    {
        if (
            Transaction.Current is not null
            || connection is not NpgsqlConnection npgsql
            || connection.State != ConnectionState.Open
        )
            throw new InvalidOperationException(
                "RLS connection scope needs a native PostgreSQL connection that EF opened; ambient transactions are unsupported."
            );

        RequireResetOnClose(connection);
        var command = new NpgsqlCommand(
            """
            SELECT CASE WHEN COALESCE(pg_catalog.current_setting(@setting, true), '')
                    OPERATOR(pg_catalog.=) ''
                THEN pg_catalog.set_config(@setting, @tenant, false) END
            """,
            npgsql
        );
        command.Parameters.AddWithValue("setting", setting);
        command.Parameters.AddWithValue("tenant", Tenant);
        return command;
    }

    private RlsTransactionLifetimes Lifetimes =>
        provider.GetRequiredService<RlsTransactionLifetimes>();

    // Records the EF transaction this interceptor just initialized as one owner lifetime.
    private void Began(TransactionEndEventData eventData, DbTransaction native, string setting) =>
        Lifetimes.Began(
            new(
                native,
                eventData.TransactionId,
                eventData.Context!.GetService<IRelationalConnection>(),
                setting,
                Tenant
            )
        );

    // Adoption needs the opt-in and an open lifetime that a selected context in this operation
    // scope began and initialized for this setting and tenant. A native transaction that no such
    // owner began, including one begun on an initialized session, has no lifetime and is rejected.
    private RlsTransactionLifetime Adoptable(
        DbConnection connection,
        DbTransaction transaction,
        string setting
    )
    {
        if (_selected?.Adoption != RlsAdoption.SameSettingAndTenant)
            throw new InvalidOperationException(
                "Begin the RLS transaction through this DbContext; adopted transactions are unsupported without RlsAdoption.SameSettingAndTenant."
            );

        if (Lifetimes.Find(transaction) is not { } lifetime || !IsJoinable(lifetime, setting))
            throw new InvalidOperationException(
                "Adopt only an open RLS transaction that a selected context in this operation scope began for this context's setting and the operation tenant."
            );

        RequireTransaction(connection, transaction);
        RequireResetOnClose(connection);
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

    // Rejects an adopter bound to a lifetime, even after that lifetime ended, and any context
    // but the owner while a lifetime is open on the native transaction. A context without a
    // setting adopts without a check or an adoption record, so only the lifetime catches it.
    // That context may come from another operation scope, so the process-wide owner record is
    // consulted rather than this scope's lifetimes.
    private void RejectForeignEnding(TransactionEventData eventData, DbTransaction transaction)
    {
        if (
            (
                eventData.Context is { } context
                && _adopted.TryGetValue(context, out var adoption)
                && adoption.TransactionId == eventData.TransactionId
            )
            || RlsTransactionOwners.HeldByAnother(
                transaction,
                eventData.TransactionId,
                eventData.Context?.GetService<IRelationalConnection>()
            )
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
    // transaction id. The joined lifetime must still be the open one on the same native object.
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
    private static NpgsqlCommand AdoptionCheck(
        DbConnection connection,
        DbTransaction transaction,
        string setting,
        string tenant
    )
    {
        var command = new NpgsqlCommand(
            """
            SELECT pg_catalog.current_setting(@setting, true) COLLATE pg_catalog."C"
                OPERATOR(pg_catalog.=) @tenant
            """,
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction
        );
        command.Parameters.AddWithValue("setting", setting);
        command.Parameters.AddWithValue("tenant", tenant);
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

    private static void RequireResetOnClose(DbConnection connection)
    {
        var options = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        if (options.NoResetOnClose || options.Multiplexing)
            throw new InvalidOperationException(
                "Use reset-enabled, non-multiplexed Npgsql connections."
            );
    }

    private static void RequireTransaction(DbConnection connection, DbTransaction? transaction)
    {
        if (
            Transaction.Current is not null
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
