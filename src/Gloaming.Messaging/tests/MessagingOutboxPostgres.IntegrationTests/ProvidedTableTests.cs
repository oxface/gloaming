using System.Data;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// The provided outbox table is identified by a StorageTable and created from the package DDL; no
// EF model maps it. These proofs cover the identity rules and the DDL's shape.
public sealed class ProvidedTableTests(PostgreSqlFixture postgres)
{
    // 31 two-byte characters and one one-byte character: 63 UTF-8 bytes.
    private static readonly string WidestName = new string('é', 31) + "x";

    public static TheoryData<string, string> UnusualTables =>
        new() { { "Mixed Case.\"Quoted\"", "out;box -- é" }, { WidestName, new string('q', 63) } };

    public static TheoryData<string, string> OverlongTables =>
        new()
        {
            { new string('s', 64), "pending" },
            { "messages", new string('q', 64) },
            // 32 characters, but 64 UTF-8 bytes.
            { "messages", new string('é', 32) },
        };

    [Theory]
    [MemberData(nameof(UnusualTables))]
    public async Task UnusualIdentifiers_InTheOutboxTableName_AreAcceptedFromDdlThroughRetention(
        string schema,
        string name
    )
    {
        string connection = await DatabaseAsync(postgres);
        var table = new StorageTable(schema, name);
        await MessagingTables.CreateOutboxAsync(connection, table, Token);
        var message = Message();
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using (var transaction = await database.BeginTransactionAsync(Token))
        {
            await new PostgresOutbox<OutboxConsumer>(table).EnqueueAsync(
                transaction,
                message,
                Token
            );
            await transaction.CommitAsync(Token);
        }

        await using (
            var transaction = await database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                Token
            )
        )
            Assert.Equal(
                1,
                (
                    await PostgresOutboxDiagnostics.ReadBacklogAsync(
                        transaction,
                        table,
                        "exports",
                        Token
                    )
                ).Eligible
            );

        var publisher = new RecordingPublisher();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await new PostgresOutboxDispatcher<OutboxConsumer>(
                table,
                publisher,
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
            ).DispatchNextAsync(database, Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);

        DateTimeOffset completedBefore;
        await using (var clock = new NpgsqlCommand("SELECT clock_timestamp()", database))
            completedBefore = new((DateTime)(await clock.ExecuteScalarAsync(Token))!);
        await using (
            var transaction = await database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                Token
            )
        )
        {
            Assert.Equal(
                1,
                await PostgresOutboxRetention.DeleteCompletedBatchAsync(
                    transaction,
                    table,
                    "exports",
                    completedBefore,
                    10,
                    Token
                )
            );
            await transaction.CommitAsync(Token);
        }

        // The configured table is distinct from the proofs' own outbox table.
        await using var proof = Context(connection);
        Assert.Empty(await proof.Set<OutboxRow>().ToArrayAsync(Token));
    }

    // PostgreSQL truncates longer identifiers, which would silently alias two configured tables,
    // so every role rejects them when it binds the table, before it touches a transaction.
    [Theory]
    [MemberData(nameof(OverlongTables))]
    public async Task Identifier_Over63Utf8Bytes_IsRejectedBeforeConnecting(
        string schema,
        string name
    )
    {
        var table = new StorageTable(schema, name);
        Assert.Throws<ArgumentException>(() => PostgresMessagingSchema.CreateOutboxTableSql(table));
        Assert.Throws<ArgumentException>(() => new PostgresOutbox<OutboxConsumer>(table));
        Assert.Throws<ArgumentException>(() =>
            new PostgresOutboxDeadLetters<OutboxConsumer>(table)
        );
        Assert.Throws<ArgumentException>(() =>
            new PostgresOutboxDispatcher<OutboxConsumer>(
                table,
                new RecordingPublisher(),
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PostgresOutboxDiagnostics.ReadBacklogAsync(
                new UntouchableTransaction(),
                table,
                "exports",
                Token
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PostgresOutboxRetention.DeleteCompletedBatchAsync(
                new UntouchableTransaction(),
                table,
                "exports",
                DateTimeOffset.UnixEpoch,
                1,
                Token
            )
        );
    }

    // The table carries its database-clock and counter defaults, its key and check constraints,
    // and the partial indexes that pending claims, dead-letter reads and retention rely on.
    [Fact]
    public async Task OutboxDdl_OnCreation_HasTheDefaultsKeyChecksAndPartialIndexes()
    {
        string connection = await DatabaseAsync(postgres);
        Assert.Equal(
            [
                "available_at=clock_timestamp()",
                "failure_count=0",
                "failures_since_redrive=0",
                "queued_at=clock_timestamp()",
                "redrive_count=0",
                "revision=0",
            ],
            await TextsAsync(
                connection,
                "SELECT column_name || '=' || column_default FROM information_schema.columns WHERE table_schema = 'messages' AND table_name = 'pending' AND column_default IS NOT NULL ORDER BY column_name COLLATE \"C\""
            )
        );
        Assert.Equal(
            [
                "ck_outbox_attempts",
                "ck_outbox_failure_metadata",
                "ck_outbox_lease",
                "ck_outbox_recovery_counts",
                "ck_outbox_recovery_state",
                "ck_outbox_redrive_metadata",
                "ck_outbox_schema",
                "PRIMARY KEY (message_id)",
            ],
            await TextsAsync(
                connection,
                "SELECT CASE contype WHEN 'c' THEN conname ELSE pg_get_constraintdef(oid) END FROM pg_constraint WHERE conrelid = 'messages.pending'::regclass AND contype IN ('c', 'p') ORDER BY contype, conname COLLATE \"C\""
            )
        );
        Assert.Equal(
            [
                "ON messages.pending USING btree (available_at, queued_at, message_id) WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NULL))",
                "ON messages.pending USING btree (message_id)",
                "ON messages.pending USING btree (route_key, dead_lettered_at, message_id) WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NOT NULL))",
                "ON messages.pending USING btree (route_key, dispatched_at, message_id) WHERE (dispatched_at IS NOT NULL)",
            ],
            await TextsAsync(
                connection,
                "SELECT definition FROM (SELECT substr(indexdef, strpos(indexdef, ' ON ') + 1) AS definition FROM pg_indexes WHERE schemaname = 'messages' AND tablename = 'pending') AS indexes ORDER BY definition COLLATE \"C\""
            )
        );
    }

    private static async Task<string[]> TextsAsync(string connection, string sql)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, database);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var texts = new List<string>();
        while (await reader.ReadAsync(Token))
            texts.Add(reader.GetString(0));
        return [.. texts];
    }
}
