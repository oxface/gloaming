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
// With RlsAdoption.SameSettingAndTenant, an adopted transaction is accepted after one read of
// its effective setting; EF then publishes it as CurrentTransaction, and no state is recorded.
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
    private (RlsScope Scope, RlsAdoption Adoption)? _selected;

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

        using var command = AdoptionCheck(connection, result, setting);
        VerifyAdoption(command.ExecuteScalar());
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

        await using var command = AdoptionCheck(connection, result, setting);
        VerifyAdoption(await command.ExecuteScalarAsync(cancellationToken));
        return result;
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
        if (Setting(context) is null)
            return;

        string tenant = Tenant;
        var connection = context!.Database.GetDbConnection();
        var current = context.Database.CurrentTransaction?.GetDbTransaction();
        if (
            command is not null
            && current is null
            && command.Transaction is null
            && ReferenceEquals(command.Connection, connection)
            && IsSession(connection, tenant)
        )
            return;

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
        // non-empty baseline; the transaction-local value is still set and verified.
        var command = new NpgsqlCommand(
            """
            SELECT CASE WHEN COALESCE(current_setting(@setting, true), '') IN ('', @session)
                THEN set_config(@setting, @tenant, true) END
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
            SELECT CASE WHEN COALESCE(current_setting(@setting, true), '') = ''
                THEN set_config(@setting, @tenant, false) END
            """,
            npgsql
        );
        command.Parameters.AddWithValue("setting", setting);
        command.Parameters.AddWithValue("tenant", Tenant);
        return command;
    }

    // Reads only the effective value: a session value on the connection is indistinguishable from
    // a transaction-local one. Either way the transaction runs under this tenant and setting.
    private NpgsqlCommand AdoptionCheck(
        DbConnection connection,
        DbTransaction transaction,
        string setting
    )
    {
        if (_selected?.Adoption != RlsAdoption.SameSettingAndTenant)
            throw new InvalidOperationException(
                "Begin the RLS transaction through this DbContext; adopted transactions are unsupported without RlsAdoption.SameSettingAndTenant."
            );

        RequireTransaction(connection, transaction);
        RequireResetOnClose(connection);
        string tenant = Tenant;
        var command = new NpgsqlCommand(
            """SELECT current_setting(@setting, true) COLLATE "C" = @tenant""",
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
