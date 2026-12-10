using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// One scoped native interceptor for a tenantless lane context. It sets no tenant setting: the
// exempt policy is the lane's only database authority. On each connection EF opens and each
// transaction the lane begins, it verifies that current_user holds the exempt role's privileges
// and bypasses no RLS, then records that open connection until it leaves the Open state. That
// record is its only state. Commands on any other connection are rejected, so a misconfigured
// login fails instead of reading or writing nothing under the tenant policy.
internal sealed class PostgresRowSecurityLaneInterceptor<TLane>(IServiceProvider provider)
    : DbTransactionInterceptor,
        IDbConnectionInterceptor,
        IDbCommandInterceptor,
        IDisposable
    where TLane : DbContext
{
    private static readonly ConditionalWeakTable<IModel, object> ValidModels = new();
    private readonly ConditionalWeakTable<DbConnection, object> _verified = new();
    private string? _role;

    public void Dispose()
    {
        foreach (var (connection, _) in _verified)
            connection.StateChange -= Ended;

        _verified.Clear();
    }

    internal void Use(string role)
    {
        if (_role is { } selected && selected != role)
            throw new InvalidOperationException(
                "Use one exempt role for an RLS lane DbContext type within an operation scope."
            );

        _role = role;
    }

    public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        try
        {
            string role = Require(eventData.Context);
            using var command = Verification(connection, null, role);
            using (var reader = command.ExecuteReader())
                Verify(reader.Read() ? Read(reader) : null, role);

            Record(connection);
        }
        catch
        {
            // EF has not counted this open yet; close it so the lane cannot use an unverified
            // connection.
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
        try
        {
            string role = Require(eventData.Context);
            await using var command = Verification(connection, null, role);
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                Verify(await reader.ReadAsync(cancellationToken) ? Read(reader) : null, role);

            Record(connection);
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
            string role = Require(eventData.Context);
            using var command = Verification(connection, result, role);
            using (var reader = command.ExecuteReader())
                Verify(reader.Read() ? Read(reader) : null, role);

            Record(connection);
            return result;
        }
        catch
        {
            // EF has not yet published CurrentTransaction, so the caller cannot dispose it. A
            // failed check also withdraws any record from the open, so the connection's later
            // commands fail too.
            Forget(connection);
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
            string role = Require(eventData.Context);
            await using var command = Verification(connection, result, role);
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                Verify(await reader.ReadAsync(cancellationToken) ? Read(reader) : null, role);

            Record(connection);
            return result;
        }
        catch
        {
            Forget(connection);
            await result.DisposeAsync();
            throw;
        }
    }

    // The lane's preconditions, checked before any SQL: its own context type, a model without
    // tenant ownership or RLS selection, no UseRls on the same options, an installed exempt role
    // and an established tenantless operation.
    private string Require(DbContext? context)
    {
        if (context is not TLane lane)
            throw new InvalidOperationException(
                "Use context-specific PostgreSQL RLS lane options."
            );

        ValidateModel(lane.Model);
        if (
            lane.GetService<IDbContextOptions>()
                .FindExtension<CoreOptionsExtension>()
                ?.Interceptors?.Any(installed => installed is PostgresTenantInterceptor<TLane>)
            == true
        )
            throw new InvalidOperationException(
                "A DbContext type installs either UseRls or UseRlsLane, not both."
            );

        string role = _role
            ?? throw new InvalidOperationException("Install UseRlsLane for this DbContext.");
        if (provider.GetRequiredService<ITenantContextAccessor>().Current.Tenant is not null)
            throw new InvalidOperationException(
                "An RLS lane requires an established TenantContext.Tenantless(); this operation selected a tenant."
            );

        return role;
    }

    // A lane model maps the tenant tables without ownership filters, ownership-validated saves
    // or tenant setup, so the exempt policy is its only database authority.
    internal static void ValidateModel(IModel model)
    {
        if (ValidModels.TryGetValue(model, out _))
            return;

        foreach (var entity in model.GetEntityTypes())
        {
            if (entity.FindTenantOwnershipProperty() is not null)
                throw new InvalidOperationException(
                    $"An RLS lane model must not declare HasTenantOwnership; {entity.DisplayName()} does."
                );

            if (entity.FindAnnotation(TenantRowSecurityExtensions.SettingAnnotation) is not null)
                throw new InvalidOperationException(
                    $"An RLS lane model must not select tables with WithRls or WithRlsPolicy; {entity.DisplayName()} does."
                );
        }

        ValidModels.AddOrUpdate(model, model);
    }

    // pg_has_role(..., 'USAGE') is how PostgreSQL decides whether a TO <role> policy applies:
    // the session must hold the role's privileges, not merely be a member without INHERIT.
    // Superuser and BYPASSRLS skip policies altogether, so neither can stand in for the policy.
    private static NpgsqlCommand Verification(
        DbConnection connection,
        DbTransaction? transaction,
        string role
    )
    {
        if (
            connection is not NpgsqlConnection npgsql
            || connection.State != ConnectionState.Open
            || (transaction is not null and not NpgsqlTransaction)
        )
            throw new InvalidOperationException(
                "An RLS lane needs a native PostgreSQL connection."
            );

        // Every name is qualified, including the operator, so the login's search path can't
        // substitute its own objects.
        var command = new NpgsqlCommand(
            """
            SELECT r.rolname::pg_catalog.text, r.rolsuper, r.rolbypassrls,
                pg_catalog.to_regrole(@role) IS NOT NULL,
                COALESCE(pg_catalog.pg_has_role(r.oid, pg_catalog.to_regrole(@role), 'USAGE'), false)
            FROM pg_catalog.pg_roles r WHERE r.rolname OPERATOR(pg_catalog.=) current_user
            """,
            npgsql,
            (NpgsqlTransaction?)transaction
        );
        command.Parameters.AddWithValue("role", role);
        return command;
    }

    private sealed record Login(
        string User,
        bool Superuser,
        bool BypassRls,
        bool RoleExists,
        bool HasRole
    );

    private static Login Read(DbDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetBoolean(1),
            reader.GetBoolean(2),
            reader.GetBoolean(3),
            reader.GetBoolean(4)
        );

    private static void Verify(Login? login, string role)
    {
        string failure = login switch
        {
            null => "the current user was not found",
            { Superuser: true } => $"login {login.User} is a superuser, which bypasses RLS",
            { BypassRls: true } => $"login {login.User} has BYPASSRLS",
            { RoleExists: false } => $"exempt role {role} does not exist",
            { HasRole: false } =>
                $"login {login.User} does not hold the privileges of exempt role {role}",
            _ => "",
        };
        if (failure.Length > 0)
            throw new InvalidOperationException(
                $"RLS lane verification failed: {failure}. Connect the lane with a separate login that inherits only the exempt role's authority."
            );
    }

    private void Record(DbConnection connection)
    {
        _verified.AddOrUpdate(connection, connection);
        connection.StateChange -= Ended;
        connection.StateChange += Ended;
    }

    // Any close, including one outside EF, ends the record; reopening needs fresh verification.
    private void Ended(object? sender, StateChangeEventArgs change)
    {
        if (change.CurrentState == ConnectionState.Open || sender is not DbConnection connection)
            return;

        Forget(connection);
    }

    private void Forget(DbConnection connection)
    {
        _verified.Remove(connection);
        connection.StateChange -= Ended;
    }

    private void Check(DbContext? context, DbCommand command)
    {
        Require(context);
        if (
            command.Connection is not { State: ConnectionState.Open } connection
            || !_verified.TryGetValue(connection, out _)
        )
            throw new InvalidOperationException(
                "RLS lane commands need a connection the lane opened or a transaction it began; the exempt role was not verified on this connection."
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
