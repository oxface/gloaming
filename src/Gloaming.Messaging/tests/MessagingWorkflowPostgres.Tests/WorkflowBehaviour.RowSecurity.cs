using System.Data.Common;
using Gloaming.Messaging.WorkflowBehaviour;
using Npgsql;

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

public sealed partial class PostgresWorkflowBehaviour
{
    // A login that only continues workflows: it cannot start one, and reads no outbox row.
    [Fact]
    public async Task ReplyTurn_UnderTenantRowSecurity_IsStoredWithItsRequestOnlyForItsTenant()
    {
        string connection = await Database();
        var methods = new WorkspaceMethods();
        var own = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        var foreign = await Start(connection, methods, new(Guid.NewGuid(), "beta"));
        string restricted = await RestrictAsync(connection, "SELECT, UPDATE", "'alpha'");

        var continued = await Continue(restricted, methods, own, true);
        Assert.Equal("activated", continued.ContinuationName);
        await using (var database = Context(restricted))
            Assert.Null(await Read(database, Runner(methods), foreign.Key));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Continue(restricted, methods, foreign, true)
        );

        // With the workflow visible, the outbox policy still refuses the other tenant's request.
        await SqlAsync(connection, "ALTER POLICY tenant ON operations.processes USING (true)");
        var denied = await Assert.ThrowsAsync<PostgresException>(() =>
            Continue(restricted, methods, foreign, true)
        );
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        Assert.Contains("\"outgoing\"", denied.MessageText, StringComparison.Ordinal);

        // Two starts and the continued turn's request.
        await AssertStored(connection, methods, own.Key, continued, outgoing: 3);
        await AssertStored(connection, methods, foreign.Key, foreign, outgoing: 3);
    }

    // Waiting for an open start needs no grant beyond the turn's own, and the row that start
    // commits is visible to the turn's tenant.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Turn_UnderTenantRowSecurityBesideAnOpenStart_WaitsAndRunsOnlyIfThatCommits(
        bool signal,
        bool startCommits
    )
    {
        string connection = await Database();
        string restricted = await RestrictAsync(
            connection,
            "SELECT, UPDATE",
            "current_setting('consumer.tenant_key', true)"
        );

        await AssertTurnWaitsForAnOpenStart(
            connection,
            restricted,
            new(Guid.NewGuid(), "alpha"),
            signal,
            startCommits,
            transaction => SetTenantAsync(transaction, "alpha")
        );
    }

    // The tenant comes from a setting of the caller's transaction, as UseRls makes it.
    [Fact]
    public async Task Workflow_UnderTenantRowSecurity_IsStartedAndReadOnlyWithItsTenantSet()
    {
        string connection = await Database();
        var methods = new WorkspaceMethods();
        string restricted = await RestrictAsync(
            connection,
            "SELECT, INSERT, UPDATE",
            "current_setting('consumer.tenant_key', true)"
        );
        var workflow = Runner(methods);
        var id = Guid.NewGuid();

        var started = await InTenantAsync("alpha", transaction =>
            workflow.StartAsync(transaction, new(id, "alpha"), new("workspace"), Token)
        );
        var continued = await InTenantAsync("alpha", transaction =>
            workflow.HandleReplyAsync(transaction, started.Key, Reply(started, true), Token)
        );
        Assert.Equal(2, continued.Version);
        Assert.Equal(
            continued,
            await InTenantAsync("alpha", transaction =>
                workflow.ReadAsync(transaction, started.Key, Token)
            )
        );
        Assert.Equal(
            continued,
            await InTenantAsync("alpha", transaction =>
                workflow.StartAsync(transaction, started.Key, new("workspace"), Token)
            )
        );

        // Without a tenant setting the row is hidden, and a new one is refused.
        Assert.Null(
            await InTenantAsync(null, transaction =>
                workflow.ReadAsync(transaction, started.Key, Token)
            )
        );
        var denied = await Assert.ThrowsAsync<PostgresException>(() =>
            InTenantAsync(null, transaction =>
                workflow.StartAsync(
                    transaction,
                    new(Guid.NewGuid(), "alpha"),
                    new("workspace"),
                    Token
                )
            )
        );
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        Assert.Contains("\"processes\"", denied.MessageText, StringComparison.Ordinal);

        await AssertStored(connection, methods, started.Key, continued, outgoing: 2);

        async Task<T> InTenantAsync<T>(string? tenant, Func<DbTransaction, Task<T>> operation)
        {
            await using var session = new NpgsqlConnection(restricted);
            await session.OpenAsync(Token);
            await using var transaction = await session.BeginTransactionAsync(Token);
            if (tenant is not null)
                await SetTenantAsync(transaction, tenant);

            T result = await operation(transaction);
            await transaction.CommitAsync(Token);
            return result;
        }
    }

    private static async Task SetTenantAsync(DbTransaction transaction, string tenant)
    {
        await using var setting = transaction.Connection!.CreateCommand();
        setting.Transaction = transaction;
        setting.CommandText = "SELECT set_config('consumer.tenant_key', $1, true)";
        setting.Parameters.Add(new NpgsqlParameter { Value = tenant });
        await setting.ExecuteNonQueryAsync(Token);
    }

    // A login of its own with these grants on the workflow table, an insert-only outbox, and one
    // tenant policy on both.
    private static async Task<string> RestrictAsync(
        string connection,
        string workflowGrants,
        string tenant
    )
    {
        string role = "workflow_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'workflow-proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA operations TO "{role}";
            GRANT {workflowGrants} ON operations.processes TO "{role}";
            GRANT INSERT ON operations.outgoing TO "{role}";
            ALTER TABLE operations.processes ENABLE ROW LEVEL SECURITY;
            ALTER TABLE operations.outgoing ENABLE ROW LEVEL SECURITY;
            CREATE POLICY tenant ON operations.processes USING (tenant_key = {tenant});
            CREATE POLICY tenant ON operations.outgoing USING (tenant_key = {tenant});
            """
        );
        return new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "workflow-proof",
        }.ConnectionString;
    }

    private static async Task SqlAsync(string connection, string sql)
    {
        await using var owner = new NpgsqlConnection(connection);
        await owner.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, owner);
        await command.ExecuteNonQueryAsync(Token);
    }
}
