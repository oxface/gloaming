using System.Text.Json;
using System.Transactions;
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

public sealed class BacklogTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task BacklogRead_BesideAnOpenWriter_DoesNotWaitAndSeesItsChangesOnlyAfterCommit()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await using var writer = Context(connection);
        await using var transaction = await writer.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        await writer.Database.ExecuteSqlRawAsync(
            "UPDATE messages.pending SET available_at = clock_timestamp() + interval '1 hour'",
            Token
        );
        await new PostgresOutbox<OutboxConsumer>(Table).EnqueueAsync(
            transaction.GetDbTransaction(),
            Message(),
            Token
        );

        var inside = await PostgresOutboxDiagnostics.ReadBacklogAsync(
            transaction.GetDbTransaction(),
            Table,
            "exports",
            Token
        );
        Assert.Equal(2, inside.Pending);
        Assert.Equal(1, inside.Eligible);
        Assert.Equal(1, inside.Delayed);

        await using var reader = Context(connection);
        await using var readerTransaction = await reader.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        var before = await PostgresOutboxDiagnostics
            .ReadBacklogAsync(readerTransaction.GetDbTransaction(), Table, "exports", Token)
            .WaitAsync(Limits.WithoutWaiting, Token);
        Assert.Equal(1, before.Pending);
        Assert.Equal(1, before.Eligible);
        Assert.Equal(0, before.Delayed);
        await transaction.CommitAsync(Token);
        var after = await PostgresOutboxDiagnostics.ReadBacklogAsync(
            readerTransaction.GetDbTransaction(),
            Table,
            "exports",
            Token
        );
        Assert.Equal(2, after.Pending);
        Assert.Equal(1, after.Eligible);
        Assert.Equal(1, after.Delayed);
    }

    [Fact]
    public async Task BacklogRole_WithMetadataOnlyGrants_CountsAdmittedRowsAndIsDeniedPayloadAndUpdate()
    {
        string connection = await DatabaseAsync(postgres);
        await EnqueueAsync(connection);
        await EnqueueAsync(
            connection,
            new(Guid.NewGuid(), "exports", "render", 1, Message().Payload, "tenant-beta")
        );
        string role = "backlog_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'diagnostic-proof';
            GRANT USAGE ON SCHEMA messages TO "{role}";
            GRANT SELECT (route_key, dispatched_at, dead_lettered_at, available_at, lease_until, queued_at)
                ON messages.pending TO "{role}";
            ALTER TABLE messages.pending ENABLE ROW LEVEL SECURITY;
            CREATE POLICY admitted_backlog ON messages.pending TO "{role}" USING (tenant_key = 'tenant-alpha');
            """
        );
        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "diagnostic-proof",
        }.ConnectionString;
        await using var database = Context(restricted);
        Assert.Equal(1, (await database.ReadBacklogAsync("exports", Token)).Pending);
        await using var denied = new NpgsqlConnection(restricted);
        await denied.OpenAsync(Token);
        foreach (
            string sql in new[]
            {
                "SELECT payload FROM messages.pending",
                "UPDATE messages.pending SET attempts = 1",
            }
        )
        {
            await using var command = new NpgsqlCommand(sql, denied);
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                command.ExecuteNonQueryAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
    }
}
