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
        string role = "workflow_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'workflow-proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA operations TO "{role}";
            GRANT SELECT, UPDATE ON operations.processes TO "{role}";
            GRANT INSERT ON operations.outgoing TO "{role}";
            ALTER TABLE operations.processes ENABLE ROW LEVEL SECURITY;
            ALTER TABLE operations.outgoing ENABLE ROW LEVEL SECURITY;
            CREATE POLICY tenant ON operations.processes USING (tenant_key = 'alpha');
            CREATE POLICY tenant ON operations.outgoing USING (tenant_key = 'alpha');
            """
        );

        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "workflow-proof",
        }.ConnectionString;

        var continued = await Continue(restricted, methods, own, true);
        Assert.Equal("activated", continued.ContinuationName);
        await using (var database = Context(restricted))
            Assert.Null(await Runner(database, methods).ReadAsync(foreign.Key, Token));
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

    private static async Task SqlAsync(string connection, string sql)
    {
        await using var owner = new NpgsqlConnection(connection);
        await owner.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, owner);
        await command.ExecuteNonQueryAsync(Token);
    }
}
