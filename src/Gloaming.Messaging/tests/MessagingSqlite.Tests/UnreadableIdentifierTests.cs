using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The tables' checks refuse every form an ordinary writer produces. GLOB stops at a NUL, so an
// identifier with one after it still passes, and stands here for a row of a table without the
// check.
public sealed class UnreadableIdentifierTests : IAsyncLifetime
{
    private const string Own = "0af76519-16cd-43dd-8448-eb211c80319c";
    private const string Unreadable = $"'{Own}' || char(0) || 'x'";

    private static readonly StorageTable Workflows = new("main", "workflow\"s");

    // One row of each table with an unreadable identifier, and the operation that reads it.
    private static readonly Dictionary<
        string,
        (string Table, string Column, string Insert, Func<SqliteConnection, Task> Read)
    > Cases = new()
    {
        ["Dispatch"] = (
            "\"billing\"\"outbox\"",
            "message_id",
            """
            INSERT INTO "main"."billing""outbox"
              (message_id, route_key, message_name, schema_version, payload, attempts)
            VALUES (UNREADABLE, 'route', 'name', 1, '{}', 0)
            """,
            session =>
                new SqliteOutboxDispatcher<UnreadableIdentifierTests>(
                    SqliteBilling.Outbox,
                    new RecordingPublisher(),
                    new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
                ).DispatchAsync(session, 1, Token)
        ),
        ["Outbox dead letters"] = (
            "\"billing\"\"outbox\"",
            "message_id",
            """
            INSERT INTO "main"."billing""outbox"
              (message_id, route_key, message_name, schema_version, payload, attempts,
               failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
            VALUES (UNREADABLE, 'route', 'name', 1, '{}', 1, 1, 1, 1, 'code', 1)
            """,
            session =>
                InTransactionAsync(session, transaction =>
                    new SqliteOutboxDeadLetters<UnreadableIdentifierTests>(
                        SqliteBilling.Outbox
                    ).ListAsync(transaction, "route", new(), Token)
                )
        ),
        ["Processing"] = (
            "\"billing_inbox\"",
            "message_id",
            """
            INSERT INTO "main"."billing_inbox"
              (subscription_key, producer_key, message_id, receipt_id, message_name, schema_version, payload)
            VALUES ('billing', 'orders', UNREADABLE, 'OWN', 'name', 1, '{}')
            """,
            session =>
                InTransactionAsync(session, transaction =>
                    new SqliteInboxProcessor<UnreadableIdentifierTests>(
                        SqliteBilling.Inbox,
                        TimeSpan.Zero
                    ).ProcessAsync(transaction, "billing", new Unreached(), batchSize: 1, Token)
                )
        ),
        ["Inbox dead letters"] = (
            "\"billing_inbox\"",
            "message_id",
            InboxDeadLetter("UNREADABLE", "'OWN'"),
            session =>
                InTransactionAsync(session, transaction =>
                    new SqliteInboxDeadLetters<UnreadableIdentifierTests>(
                        SqliteBilling.Inbox
                    ).ListAsync(transaction, "billing", "orders", new(), Token)
                )
        ),
        ["Inbox dead letter"] = (
            "\"billing_inbox\"",
            "receipt_id",
            InboxDeadLetter("'OWN'", "UNREADABLE"),
            session =>
                InTransactionAsync(session, transaction =>
                    new SqliteInboxDeadLetters<UnreadableIdentifierTests>(
                        SqliteBilling.Inbox
                    ).GetAsync(transaction, "billing", "orders", Guid.Parse(Own), Token)
                )
        ),
        ["Release"] = (
            "\"due\"\"intents\"",
            "message_id",
            """
            INSERT INTO "main"."due""intents"
              (scope_key, schedule_id, occurrence_id, due_at, state, message_id, route_key,
               message_name, schema_version, payload)
            VALUES ('billing', 'OWN', 'OWN', 0, 1, UNREADABLE, 'route', 'name', 1, '{}')
            """,
            session =>
                InTransactionAsync(session, transaction =>
                    new SqliteDueIntents<UnreadableIdentifierTests>(
                        SqliteScheduling.DueIntents,
                        SqliteBilling.Outbox
                    ).ReleaseAsync(transaction, "billing", DateTimeOffset.UnixEpoch, 10, Token)
                )
        ),
        ["Workflow"] = (
            "\"workflow\"\"s\"",
            "pending_command_id",
            """
            INSERT INTO "main"."workflow""s"
              (workflow_type, id, definition_version, version, status, continuation_name,
               pending_command_id, initial_input, state, operations)
            VALUES ('workspace', 'OWN', 1, 1, 1, 'created', UNREADABLE, '{}', '{}', '{"Protocol":1,"Operations":[]}')
            """,
            session =>
                InTransactionAsync(session, transaction =>
                    new SqliteWorkflow<UnreadableIdentifierTests, object, object>(
                        Workflows,
                        new SqliteOutbox<UnreadableIdentifierTests>(SqliteBilling.Outbox),
                        new WorkflowBuilder<object, object>("workspace", 1, new())
                            .StartWith(
                                new StartHandler<object, object>(
                                    (_, _) => throw new InvalidOperationException()
                                )
                            )
                            .Build()
                    ).ReadAsync(transaction, new(Guid.Parse(Own)), Token)
                )
        ),
    };

    private readonly string _connection = SqliteBilling.NewDatabase();
    private readonly SqliteConnection _session = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Reads => [.. Cases.Keys];

    public async ValueTask InitializeAsync()
    {
        _session.ConnectionString = _connection;
        await _session.OpenAsync(Token);
        await ExecuteAsync(
            $"""
            {SqliteBilling.Ddl}
            {SqliteScheduling.Ddl}
            {SqliteMessagingSchema.CreateWorkflowTableSql(Workflows)}
            """
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _session.DisposeAsync();
        SqliteBilling.DeleteDatabase(_connection);
    }

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task StoredIdentifier_ThatCannotBeRead_IsRejectedAsCorruptNamingItsColumn(
        string read
    )
    {
        var (table, column, insert, operation) = Cases[read];
        await ExecuteAsync(
            insert
                .Replace("UNREADABLE", Unreadable, StringComparison.Ordinal)
                .Replace("OWN", Own, StringComparison.Ordinal)
        );

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => operation(_session));

        Assert.Contains(table, refused.Message, StringComparison.Ordinal);
        Assert.Contains(column, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Own, refused.Message, StringComparison.Ordinal);
    }

    // One statement claims every message of a dispatch, so the transaction that refuses the unreadable row
    // gives back the messages in front of it too. A dispatch of one message publishes them.
    [Fact]
    public async Task Claim_ThatReachesAnUnreadableIdentifier_ClaimsNothing()
    {
        var front = Guid.NewGuid();
        await ExecuteAsync(
            $$"""
            INSERT INTO "main"."billing""outbox"
              (message_id, route_key, message_name, schema_version, payload, attempts, available_at)
            VALUES ('{{front}}', 'route', 'name', 1, '{}', 0, 1), ({{Unreadable}}, 'route', 'name', 1, '{}', 0, 2)
            """
        );
        var publisher = new RecordingPublisher();
        var dispatcher = new SqliteOutboxDispatcher<UnreadableIdentifierTests>(
            SqliteBilling.Outbox,
            publisher,
            new()
        );

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            dispatcher.DispatchAsync(_session, 10, Token)
        );

        Assert.Empty(publisher.Messages);
        await using (var claimed = _session.CreateCommand())
        {
            claimed.CommandText =
                "SELECT count(*) FROM \"billing\"\"outbox\" WHERE attempts > 0 OR lease_token IS NOT NULL";
            Assert.Equal(0L, await claimed.ExecuteScalarAsync(Token));
        }

        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(_session, 1, Token)
        );
        Assert.Equal(front, Assert.Single(publisher.Messages).MessageId);
    }

    private static string InboxDeadLetter(string messageId, string receiptId) => $$"""
        INSERT INTO "main"."billing_inbox"
          (subscription_key, producer_key, message_id, receipt_id, message_name, schema_version,
           payload, failure_count, failures_since_redrive, last_failed_at, last_failure_code,
           dead_lettered_at)
        VALUES ('billing', 'orders', {{messageId}}, {{receiptId}}, 'name', 1, '{}', 1, 1, 1, 'code', 1)
        """;

    private static async Task InTransactionAsync(
        SqliteConnection session,
        Func<SqliteTransaction, Task> operation
    )
    {
        await using var transaction = session.BeginTransaction();
        await operation(transaction);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = _session.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class Unreached : IInboxHandler<UnreadableIdentifierTests>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The delivery has no identity to handle.");
    }
}
