using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

public sealed class PostgresWorkflowRetentionLockTests(PostgreSqlFixture postgres)
    : ServerWorkflowRetentionBehaviour(new PostgresWorkflowHarness(postgres))
{
    // A deletion waits for every lock on a row, also for the weakest, which a foreign key to the
    // table takes. So the read asks for the strongest, and passes a workflow that it can't have.
    [Fact]
    public async Task WorkflowRetention_BesideAReaderThatHoldsAWorkflow_PassesItWithoutWaiting()
    {
        string connection = await Database();
        var keys = await CompleteSeveral(connection, 3);
        await using var reader = await Session.BeginAsync(this, connection);
        await reader.ExecuteAsync(
            $"SELECT FROM operations.processes WHERE id = '{keys[0].Id:D}' FOR KEY SHARE"
        );

        await using var retention = await Session.BeginAsync(this, connection);
        Assert.Equal(1, await Delete(retention.Transaction, 1));
        await retention.Transaction.CommitAsync(Token);

        Assert.Equal([true, false, true], await AreStored(connection, keys));
    }

    // The grants and policies that the package's README names for a login of its own.
    [Fact]
    public async Task WorkflowRetentionRole_WithTheDocumentedGrants_DeletesOnlyAdmittedRowsAndIsDeniedStateAndUpdates()
    {
        string connection = await Database();
        var keys = await CompleteSeveral(connection, 2);
        var foreign = new WorkflowKey(Guid.NewGuid(), "beta");
        await Complete(connection, foreign, Cutoff.AddDays(-1));
        string role = "retention_" + Guid.NewGuid().ToString("N");
        const string finished = "status = 2 AND tenant_key IS NULL";
        await PostgresWorkflowHarness.SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'retention-proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA operations TO "{role}";
            GRANT DELETE, SELECT (workflow_type, id, status, completed_at), UPDATE (completed_at)
                ON operations.processes TO "{role}";
            GRANT SELECT (tenant_key) ON operations.processes TO "{role}";
            ALTER TABLE operations.processes ENABLE ROW LEVEL SECURITY;
            CREATE POLICY find ON operations.processes FOR SELECT TO "{role}" USING ({finished});
            CREATE POLICY hold ON operations.processes FOR UPDATE TO "{role}" USING ({finished}) WITH CHECK (false);
            CREATE POLICY remove ON operations.processes FOR DELETE TO "{role}" USING ({finished});
            """
        );
        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "retention-proof",
        }.ConnectionString;

        await using (var retention = await Session.BeginAsync(this, restricted))
        {
            Assert.Equal(2, await Delete(retention.Transaction, 10));
            await retention.Transaction.CommitAsync(Token);
        }

        Assert.Equal([false, false, true], await AreStored(connection, [.. keys, foreign]));
        await Complete(connection, keys[0], Cutoff.AddDays(-1));
        foreach (
            string denied in new[]
            {
                "SELECT state FROM operations.processes",
                "UPDATE operations.processes SET completed_at = NULL",
            }
        )
            Assert.Equal(
                PostgresErrorCodes.InsufficientPrivilege,
                (
                    await Assert.ThrowsAsync<PostgresException>(() =>
                        PostgresWorkflowHarness.SqlAsync(restricted, denied)
                    )
                ).SqlState
            );
    }
}
