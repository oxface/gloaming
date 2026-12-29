using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxRecoveryProof;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

public sealed class RetentionTests(PostgreSqlFixture postgres)
{
    private static readonly DateTimeOffset Cutoff = new(2020, 1, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OutboxRetentionBatch_WithEqualCompletionTimes_DeletesInUuidOrderUpToTheBatchSize()
    {
        string connection = await DatabaseAsync(postgres);
        Guid[] ids =
        [
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Guid.Parse("00000000-0000-0000-0000-000000000003"),
        ];
        foreach (Guid id in ids.Reverse())
            await EnqueueAsync(connection, Message(id));

        await CompleteAllAsync(connection);
        await using var database = Context(connection);
        Assert.Equal(
            2,
            await database.DeleteCompletedBatchAsync(
                "exports",
                Cutoff.ToOffset(TimeSpan.FromHours(3)),
                2,
                Token
            )
        );
        Assert.Equal(
            ids[2],
            (await database.Set<OutboxRow>().AsNoTracking().SingleAsync(Token)).MessageId
        );
        Assert.Equal(1, await database.DeleteCompletedBatchAsync("exports", Cutoff, 2, Token));
        Assert.Equal(0, await database.DeleteCompletedBatchAsync("exports", Cutoff, 2, Token));
        await EnqueueAsync(connection, Message(ids[0]));
        Assert.Equal(1, await database.Set<OutboxRow>().CountAsync(Token));
    }

    // Retention passes a locked message, but waits for a lock on the table.
    [Fact]
    public async Task OutboxRetention_CancelledWhileWaiting_DeletesNothingAndCanBeRepeated()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await CompleteAllAsync(connection);
        await using var blocker = new NpgsqlConnection(connection);
        await blocker.OpenAsync(Token);
        await using var locked = await blocker.BeginTransactionAsync(Token);
        await using (
            var command = new NpgsqlCommand(
                "LOCK TABLE messages.pending IN EXCLUSIVE MODE",
                blocker,
                locked
            )
        )
            await command.ExecuteNonQueryAsync(Token);
        await using var database = Context(Named(connection, "cancel-retention"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var operation = database.DeleteCompletedBatchAsync(
            "exports",
            Cutoff,
            1,
            cancellation.Token
        );
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            applicationName: "cancel-retention",
            cancellationToken: Token
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(operation, cancellation)
        );
        await locked.RollbackAsync(Token);

        await using var fresh = Context(connection);
        Assert.Equal(1, await fresh.DeleteCompletedBatchAsync("exports", Cutoff, 1, Token));
    }

    // PostgreSQL lets a login lock a row only when it may update a column, and the policy for
    // updates admits the row. No publisher sends last_redriven_at. The policy's check refuses the
    // update that the grant allows.
    [Fact]
    public async Task OutboxRetentionRole_WithTheDocumentedGrants_DeletesOnlyAdmittedRowsAndIsDeniedPayloadAndUpdates()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await EnqueueAsync(
            connection,
            new(Guid.NewGuid(), "exports", "render", 1, Message().Payload, "tenant-beta")
        );
        await CompleteAllAsync(connection);
        await EnqueueAsync(connection);
        string role = "retention_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'retention-proof';
            GRANT USAGE ON SCHEMA messages TO "{role}";
            GRANT SELECT(message_id, route_key, dispatched_at, dead_lettered_at, lease_token, lease_until), UPDATE(last_redriven_at), DELETE
                ON messages.pending TO "{role}";
            ALTER TABLE messages.pending ENABLE ROW LEVEL SECURITY;
            CREATE POLICY admitted_read ON messages.pending FOR SELECT TO "{role}" USING (tenant_key = 'tenant-alpha');
            CREATE POLICY completed_lock ON messages.pending FOR UPDATE TO "{role}" USING (tenant_key = 'tenant-alpha' AND dispatched_at IS NOT NULL) WITH CHECK (false);
            CREATE POLICY completed_delete ON messages.pending FOR DELETE TO "{role}" USING
                (tenant_key = 'tenant-alpha' AND dispatched_at IS NOT NULL AND dead_lettered_at IS NULL AND lease_token IS NULL AND lease_until IS NULL);
            """
        );
        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "retention-proof",
        }.ConnectionString;
        await using var database = Context(restricted);
        await using var native = new NpgsqlConnection(restricted);
        await native.OpenAsync(Token);
        foreach (
            string sql in new[]
            {
                "SELECT payload FROM messages.pending",
                "UPDATE messages.pending SET attempts = 1",
                "UPDATE messages.pending SET last_redriven_at = NULL",
                "SELECT * FROM messages.business",
            }
        )
        {
            await using var command = new NpgsqlCommand(sql, native);
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                command.ExecuteNonQueryAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        Assert.Equal(1, await database.DeleteCompletedBatchAsync("exports", Cutoff, 10, Token));
        await using (
            var bypass = new NpgsqlCommand(
                "DELETE FROM messages.pending WHERE dispatched_at IS NULL",
                native
            )
        )
            Assert.Equal(0, await bypass.ExecuteNonQueryAsync(Token));
        await using var owner = Context(connection);
        Assert.Equal(2, await owner.Set<OutboxRow>().CountAsync(Token));
    }

    private static Task CompleteAllAsync(string connection) =>
        SqlAsync(
            connection,
            "UPDATE messages.pending SET dispatched_at = '2020-01-01Z', lease_token = NULL, lease_until = NULL WHERE dead_lettered_at IS NULL"
        );

    private static string Named(string connection, string name) =>
        new NpgsqlConnectionStringBuilder(connection) { ApplicationName = name }.ConnectionString;
}
