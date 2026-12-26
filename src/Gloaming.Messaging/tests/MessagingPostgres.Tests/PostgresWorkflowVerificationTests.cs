using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

public sealed class PostgresWorkflowVerificationTests(PostgreSqlFixture postgres)
    : WorkflowSuite(new PostgresWorkflowHarness(postgres))
{
    // SilentTableDifferenceTests has the same proof for an outbox without its claim index.
    [Fact]
    public async Task WorkflowTableWithoutACheckAndWithAnotherKeyType_WhereEveryCallSucceeds_FailsVerification()
    {
        string connection = await Database();
        await using var checks = new NpgsqlConnection(connection);
        await checks.OpenAsync(Token);
        await PostgresMessagingSchema.VerifyWorkflowTableAsync(checks, Processes, Token);
        await PostgresWorkflowHarness.SqlAsync(
            connection,
            """
            ALTER TABLE operations.processes DROP CONSTRAINT ck_workflow_versions;
            ALTER TABLE operations.processes ALTER COLUMN workflow_type TYPE text;
            """
        );

        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid()));
        var continued = await Continue(connection, methods, started, true);
        await AssertStored(connection, methods, started.Key, continued, outgoing: 2);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyWorkflowTableAsync(checks, Processes, Token)
        );
        string[] differences = failure.Message.Split('\n')[1..];
        Assert.Equal(2, differences.Length);
        Assert.Contains("column workflow_type ", differences[0], StringComparison.Ordinal);
        Assert.Contains("definition_version", differences[1], StringComparison.Ordinal);
    }
}
