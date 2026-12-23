using System.Data;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

// The provided inbox table is identified by a StorageTable and created from the package DDL;
// no EF model maps it. These proofs cover the identity rules and the DDL's shape.
public sealed class ProvidedTableTests(PostgreSqlFixture postgres)
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("in\0box")]
    public void TableIdentity_WithANullBlankOrNulName_IsRejected(string? name)
    {
        Assert.ThrowsAny<ArgumentException>(() => new StorageTable(name!, "inbox"));
        Assert.ThrowsAny<ArgumentException>(() => new StorageTable("fixed", name!));
    }

    // PostgreSQL truncates longer identifiers, which would silently alias two configured
    // tables. The limit counts UTF-8 bytes, not characters.
    [Fact]
    public async Task Identifier_AtTheLimitOf63Utf8BytesOrOneOver_IsAdmittedOnlyAtTheLimit()
    {
        string longest = new string('é', 31) + "a";
        var admitted = new StorageTable(longest, longest);
        _ = new PostgresInbox<InboxConsumer>(admitted);
        _ = new PostgresInboxDeadLetters<InboxConsumer>(admitted);
        _ = new PostgresInboxProcessor<InboxConsumer>(admitted, new(TimeSpan.FromSeconds(1)));
        _ = PostgresMessagingSchema.CreateInboxTableSql(admitted);

        string tooLong = new('é', 32);
        foreach (var table in new[] { new StorageTable(tooLong, "inbox"), new("fixed", tooLong) })
        {
            Assert.Throws<ArgumentException>(() => new PostgresInbox<InboxConsumer>(table));
            Assert.Throws<ArgumentException>(() =>
                new PostgresInboxDeadLetters<InboxConsumer>(table)
            );
            Assert.Throws<ArgumentException>(() =>
                new PostgresInboxProcessor<InboxConsumer>(table, new(TimeSpan.FromSeconds(1)))
            );
            Assert.Throws<ArgumentException>(() =>
                PostgresMessagingSchema.CreateInboxTableSql(table)
            );
            Assert.Throws<ArgumentException>(() =>
                new ServiceCollection().AddPostgresInbox<InboxConsumer>(table)
            );
            Assert.Throws<ArgumentException>(() =>
                new ServiceCollection().AddPostgresInboxDeadLetters<InboxConsumer>(table)
            );
            Assert.Throws<ArgumentException>(() =>
                new ServiceCollection().AddPostgresInboxProcessor<InboxConsumer>(
                    table,
                    new(TimeSpan.FromSeconds(1))
                )
            );
            await Assert.ThrowsAsync<ArgumentException>(() =>
                PostgresInboxRetention.DeleteProcessedBatchAsync(
                    new UntouchableTransaction(),
                    table,
                    "render",
                    "exports",
                    DateTimeOffset.UnixEpoch,
                    1,
                    Token
                )
            );
        }
    }

    [Fact]
    public async Task InboxDdl_OnCreation_HasTheKeyChecksDefaultsAndPartialIndexes()
    {
        string connection = await DatabaseAsync(postgres);
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);

        Assert.Equal(
            [
                "c:ck_inbox_failure_metadata",
                "c:ck_inbox_receipt",
                "c:ck_inbox_recovery_counts",
                "c:ck_inbox_recovery_state",
                "c:ck_inbox_redrive_metadata",
                "c:ck_inbox_schema",
                "p:PRIMARY KEY (subscription_key, producer_key, message_id)",
            ],
            await ReadAsync(
                database,
                """
                SELECT contype::text || ':' || CASE contype WHEN 'p' THEN pg_get_constraintdef(oid) ELSE conname::text END
                FROM pg_constraint WHERE conrelid = 'receiver.inbox'::regclass AND contype IN ('c', 'p') ORDER BY 1
                """
            )
        );
        // Pending claims, dead-letter reads and retention each have their partial index.
        Assert.Equal(
            [
                "(subscription_key, available_at, received_at) WHERE ((processed_at IS NULL) AND (dead_lettered_at IS NULL))",
                "(subscription_key, producer_key, dead_lettered_at, message_id) WHERE ((processed_at IS NULL) AND (dead_lettered_at IS NOT NULL))",
                "(subscription_key, producer_key, processed_at, message_id) WHERE ((processed_at IS NOT NULL) AND (dead_lettered_at IS NULL))",
            ],
            await ReadAsync(
                database,
                """
                SELECT substring(pg_get_indexdef(indexrelid) FROM ' USING btree (.*)$')
                FROM pg_index WHERE indrelid = 'receiver.inbox'::regclass AND NOT indisprimary ORDER BY 1
                """
            )
        );
        // Database time and receipt generation, a required message name, the bounded failure
        // code and the nullable completion time.
        Assert.Equal(
            [
                "last_failure_code:null:character varying(128):",
                "message_name:not null:text:",
                "processed_at:null:timestamp with time zone:",
                "receipt_id:not null:uuid:gen_random_uuid()",
                "received_at:not null:timestamp with time zone:clock_timestamp()",
            ],
            await ReadAsync(
                database,
                """
                SELECT a.attname::text || ':' || CASE WHEN a.attnotnull THEN 'not null' ELSE 'null' END || ':'
                    || format_type(a.atttypid, a.atttypmod) || ':'
                    || coalesce(pg_get_expr(d.adbin, d.adrelid), '')
                FROM pg_attribute a
                LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                WHERE a.attrelid = 'receiver.inbox'::regclass
                    AND a.attname IN ('last_failure_code', 'message_name', 'processed_at', 'receipt_id', 'received_at')
                ORDER BY 1
                """
            )
        );
    }

    // Names are quoted, never folded: a schema and table that need quoting work end to end and
    // stay distinct from the default inbox.
    [Fact]
    public async Task QuotedIdentifiers_WithCaseAndPunctuation_WorkThroughIntakeProcessingAndRetention()
    {
        string connection = await DatabaseAsync(postgres);
        var table = new StorageTable("Mixed \"Schema\"", "Inbox.Table");
        await MessagingTables.CreateInboxAsync(connection, table, Token);
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        var message = Message();

        await using (
            var intake = await database.BeginTransactionAsync(IsolationLevel.ReadCommitted, Token)
        )
        {
            Assert.Equal(
                InboxReceiveResult.Queued,
                await new PostgresInbox<InboxConsumer>(table).ReceiveAsync(
                    intake,
                    "render",
                    message,
                    Token
                )
            );
            await intake.CommitAsync(Token);
        }

        var handler = new RecordingHandler();
        await using (
            var processing = await database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                Token
            )
        )
        {
            Assert.Equal(
                InboxProcessingResult.Processed,
                await new PostgresInboxProcessor<InboxConsumer>(
                    table,
                    new(TimeSpan.FromSeconds(1))
                ).ProcessNextAsync(processing, "render", handler, Token)
            );
            await processing.CommitAsync(Token);
        }

        Assert.Equal(message.MessageId, Assert.Single(handler.Handled));
        Assert.Equal(["0"], await ReadAsync(database, "SELECT count(*)::text FROM receiver.inbox"));
        await using (
            var backdate = new NpgsqlCommand(
                "UPDATE \"Mixed \"\"Schema\"\"\".\"Inbox.Table\" SET processed_at = '2020-01-01Z'",
                database
            )
        )
            Assert.Equal(1, await backdate.ExecuteNonQueryAsync(Token));

        await using var retention = await database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        Assert.Equal(
            1,
            await PostgresInboxRetention.DeleteProcessedBatchAsync(
                retention,
                table,
                "render",
                "exports",
                new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero),
                10,
                Token
            )
        );
        await retention.CommitAsync(Token);
    }

    private static async Task<string[]> ReadAsync(NpgsqlConnection database, string sql)
    {
        await using var command = new NpgsqlCommand(sql, database);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var values = new List<string>();
        while (await reader.ReadAsync(Token))
            values.Add(reader.GetString(0));
        values.Sort(StringComparer.Ordinal);
        return [.. values];
    }

    private sealed class RecordingHandler : IInboxHandler<InboxConsumer>
    {
        internal List<Guid> Handled { get; } = [];

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            Handled.Add(delivery.Message.MessageId);
            return Task.CompletedTask;
        }
    }
}
