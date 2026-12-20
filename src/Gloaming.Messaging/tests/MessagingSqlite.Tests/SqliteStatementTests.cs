using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// SQLite statements the shared storage suite never runs: route selection, retry delays and the
// backlog's delayed count, dead-letter paging and redrive fences, retention cutoffs and scope, and
// the backlog read's query plan. Each proof uses its own database file.
public sealed class SqliteStatementTests : IAsyncLifetime
{
    private const string Subscription = "billing";
    private const string Producer = "orders";

    private static readonly StorageTable OutboxTable = SqliteBilling.Outbox;
    private static readonly StorageTable InboxTable = SqliteBilling.Inbox;

    private readonly string connection = SqliteBilling.NewDatabase();
    private readonly List<SqliteConnection> opened = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var setup = await OpenAsync();
        await using var command = setup.CreateCommand();
        command.CommandText = SqliteBilling.Ddl;
        await command.ExecuteNonQueryAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var each in opened)
            await each.DisposeAsync();
        SqliteBilling.DeleteDatabase(connection);
    }

    // The claim filters routes through json_each over the selected route keys: the older
    // message on an unselected route stays queued.
    [Fact]
    public async Task ADispatcherWithRouteKeysClaimsOnlyThoseRoutes()
    {
        var unselected = Outgoing("route.a");
        var selected = Outgoing("route.b");
        await EnqueueAsync(unselected, selected);
        var publisher = new RecordingPublisher();
        var dispatcher = new SqliteOutboxDispatcher<SqliteStatementTests>(
            OutboxTable,
            publisher,
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero) { RouteKeys = ["route.b", "route.c"] }
        );
        var session = await OpenAsync();

        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(session, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(session, Token)
        );
        Assert.Equal([selected.MessageId], publisher.Published);
    }

    // A failure with a retry delay moves available_at into the future: the claim skips the message
    // and the backlog counts it delayed, apart from an eligible one.
    [Fact]
    public async Task ARetryDelayDefersTheMessageAndTheBacklogCountsItDelayed()
    {
        var deferred = Outgoing("route.a");
        await EnqueueAsync(deferred);
        var session = await OpenAsync();
        var failing = new SqliteOutboxDispatcher<SqliteStatementTests>(
            OutboxTable,
            new RecordingPublisher(fail: true),
            new(TimeSpan.FromSeconds(30), TimeSpan.FromHours(1))
        );
        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await failing.DispatchNextAsync(session, Token)
        );
        Assert.Equal(OutboxDispatchResult.NoWork, await failing.DispatchNextAsync(session, Token));
        await EnqueueAsync(Outgoing("route.a"));

        await using var transaction = session.BeginTransaction(deferred: true);
        var backlog = await SqliteOutboxDiagnostics.ReadBacklogAsync(
            transaction,
            OutboxTable,
            "route.a",
            Token
        );
        Assert.Equal(
            (Pending: 2L, Eligible: 1L, Delayed: 1L, Leased: 0L, DeadLetters: 0L),
            (
                backlog.Pending,
                backlog.Eligible,
                backlog.Delayed,
                backlog.Leased,
                backlog.DeadLetters
            )
        );
        Assert.NotNull(backlog.OldestEligibleAge);
        await transaction.CommitAsync(Token);
    }

    // Retention keeps dispatched rows, so a backlog read that scanned them would cost the
    // retained history on every poll. The statement the read runs, captured with SQLite's trace
    // hook, counts pending rows from the pending index and dead letters from the dead-letter
    // index; no step scans the table itself.
    [Fact]
    public async Task BacklogReadUsesThePendingAndDeadLetterIndexesAndNoDispatchedRow()
    {
        var session = await OpenAsync();
        var traced = new List<string>();
        SQLitePCL.raw.sqlite3_trace(
            session.Handle,
            (SQLitePCL.strdelegate_trace)((_, statement) => traced.Add(statement)),
            null
        );
        await using (var transaction = session.BeginTransaction(deferred: true))
        {
            await SqliteOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                OutboxTable,
                "route.a",
                Token
            );
            await transaction.CommitAsync(Token);
        }

        SQLitePCL.raw.sqlite3_trace(session.Handle, (SQLitePCL.strdelegate_trace?)null, null);
        await using var plan = session.CreateCommand();
        plan.CommandText =
            "EXPLAIN QUERY PLAN "
            + Assert.Single(traced, text =>
                text.Contains("dead_lettered_at IS NOT NULL", StringComparison.Ordinal)
            );
        var steps = new List<string>();
        await using (var reader = await plan.ExecuteReaderAsync(Token))
            while (await reader.ReadAsync(Token))
                steps.Add(reader.GetString(3));

        string table = $"main.{OutboxTable.Name}";
        Assert.Contains(steps, step =>
            step.StartsWith(
                $"SCAN {table} USING INDEX {OutboxTable.Name}_pending",
                StringComparison.Ordinal
            )
        );
        Assert.Contains(steps, step =>
            step.StartsWith(
                $"SEARCH {table} USING INDEX {OutboxTable.Name}_dead_letters",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(steps, step => step == $"SCAN {table}");
    }

    // An inbox failure with a retry delay moves available_at into the future, and the processing
    // step's claim skips the delivery until then; without a delay the next step takes it again.
    [Theory]
    [InlineData(0, InboxProcessingResult.FailureRecorded)]
    [InlineData(3600, InboxProcessingResult.NoWork)]
    public async Task AnInboxRetryDelayDefersTheDelivery(int seconds, InboxProcessingResult next)
    {
        var session = await OpenAsync();
        await ReceiveAsync(session, Incoming());
        var processor = new SqliteInboxProcessor<SqliteStatementTests>(
            InboxTable,
            new(TimeSpan.FromSeconds(seconds))
        );

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(session, processor, new FailingHandler())
        );
        Assert.Equal(next, await StepAsync(session, processor, new FailingHandler()));
    }

    // Pages follow (dead_lettered_at, message_id), not the message id alone: the three code.x
    // letters are dead-lettered in the reverse of their id order, and a page of one walks them in
    // dead-letter order. Paging also selects by failure code and stays inside the route; the shared
    // suite proves the continuation itself.
    [Fact]
    public async Task DeadLetterPagesFollowDeadLetterTimeAndStayInTheirCodeAndRoute()
    {
        var coded = Enumerable.Range(0, 3).Select(_ => Outgoing("route.a")).ToArray();
        await EnqueueAsync(coded);
        var session = await OpenAsync();
        await DeadLetterAsync(session, "code.x", coded.Length);
        var other = Outgoing("route.a");
        await EnqueueAsync(other);
        await DeadLetterAsync(session, "code.y", 1);

        // Ids are stored as lowercase text; the highest one is dead-lettered first.
        Guid[] expected =
        [
            .. coded
                .Select(message => message.MessageId)
                .OrderByDescending(id => id.ToString("D"), StringComparer.Ordinal),
        ];
        long first = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds();
        for (int index = 0; index < expected.Length; index++)
            await SetDeadLetteredAtAsync(session, expected[index], first + index);
        var store = new SqliteOutboxDeadLetters<SqliteStatementTests>(OutboxTable);

        await using var transaction = session.BeginTransaction(deferred: true);
        List<Guid> walked = [];
        string? cursor = null;
        do
        {
            var page = await store.ListAsync(
                transaction,
                "route.a",
                new(1, "code.x", cursor),
                Token
            );
            walked.AddRange(page.Items.Select(item => item.MessageId));
            cursor = page.NextCursor;
        } while (cursor is not null && walked.Count <= expected.Length);
        Assert.Equal(expected, walked);

        var codeY = await store.ListAsync(transaction, "route.a", new(10, "code.y"), Token);
        Assert.Equal(other.MessageId, Assert.Single(codeY.Items).MessageId);
        Assert.Empty((await store.ListAsync(transaction, "route.b", new(10), Token)).Items);
        await transaction.CommitAsync(Token);
    }

    // An outbox redrive applies only at the observed revision on the message's own route.
    [Fact]
    public async Task AnOutboxRetryNeedsTheCurrentRevisionOnItsRoute()
    {
        var message = Outgoing("route.a");
        await EnqueueAsync(message);
        var session = await OpenAsync();
        await DeadLetterAsync(session, "code.x", 1);
        var store = new SqliteOutboxDeadLetters<SqliteStatementTests>(OutboxTable);

        await using (var transaction = session.BeginTransaction(deferred: true))
        {
            var letter = await store.GetAsync(transaction, "route.a", message.MessageId, Token);
            Assert.NotNull(letter);
            Assert.Equal(
                OutboxRetryResult.NotApplied,
                await store.RetryAsync(
                    transaction,
                    "route.a",
                    message.MessageId,
                    letter.Revision + 1,
                    Token
                )
            );
            Assert.Equal(
                OutboxRetryResult.NotApplied,
                await store.RetryAsync(
                    transaction,
                    "route.b",
                    message.MessageId,
                    letter.Revision,
                    Token
                )
            );
            Assert.Equal(
                OutboxRetryResult.Retried,
                await store.RetryAsync(
                    transaction,
                    "route.a",
                    message.MessageId,
                    letter.Revision,
                    Token
                )
            );
            await transaction.CommitAsync(Token);
        }

        var publisher = new RecordingPublisher();
        var dispatcher = new SqliteOutboxDispatcher<SqliteStatementTests>(
            OutboxTable,
            publisher,
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        );
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(session, Token)
        );
        Assert.Equal([message.MessageId], publisher.Published);
    }

    // An inbox redrive applies only to the observed receipt and revision, in its subscription and
    // producer.
    [Fact]
    public async Task AnInboxRetryNeedsTheReceiptRevisionAndProducer()
    {
        var message = Incoming();
        var session = await OpenAsync();
        await ReceiveAsync(session, message);
        await ProcessAsync(session, new FailingHandler());
        var store = new SqliteInboxDeadLetters<SqliteStatementTests>(InboxTable);

        await using var transaction = session.BeginTransaction(deferred: true);
        var letter = Assert.Single(
            (await store.ListAsync(transaction, Subscription, Producer, new(), Token)).Items
        );
        Assert.Equal(
            InboxRetryResult.NotApplied,
            await store.RetryAsync(
                transaction,
                Subscription,
                Producer,
                message.MessageId,
                Guid.NewGuid(),
                letter.Revision,
                Token
            )
        );
        Assert.Equal(
            InboxRetryResult.NotApplied,
            await store.RetryAsync(
                transaction,
                Subscription,
                Producer,
                message.MessageId,
                letter.ReceiptId,
                letter.Revision + 1,
                Token
            )
        );
        Assert.Equal(
            InboxRetryResult.NotApplied,
            await store.RetryAsync(
                transaction,
                Subscription,
                "other",
                message.MessageId,
                letter.ReceiptId,
                letter.Revision,
                Token
            )
        );
        Assert.Equal(
            InboxRetryResult.Retried,
            await store.RetryAsync(
                transaction,
                Subscription,
                Producer,
                message.MessageId,
                letter.ReceiptId,
                letter.Revision,
                Token
            )
        );
        await transaction.CommitAsync(Token);
    }

    // Retention compares the cutoff with the database clock and deletes only its own route.
    [Fact]
    public async Task OutboxRetentionRefusesAFutureCutoffAndDeletesOnlyItsRoute()
    {
        await EnqueueAsync(Outgoing("route.a"));
        var session = await OpenAsync();
        var dispatcher = new SqliteOutboxDispatcher<SqliteStatementTests>(
            OutboxTable,
            new RecordingPublisher(),
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        );
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(session, Token)
        );
        await Task.Delay(20, Token);

        await using var transaction = session.BeginTransaction(deferred: true);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("completedBefore", () =>
            SqliteOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                OutboxTable,
                "route.a",
                DateTimeOffset.UtcNow.AddMinutes(5),
                10,
                Token
            )
        );
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddMilliseconds(-5);
        Assert.Equal(
            0,
            await SqliteOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                OutboxTable,
                "route.b",
                cutoff,
                10,
                Token
            )
        );
        Assert.Equal(
            1,
            await SqliteOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                OutboxTable,
                "route.a",
                cutoff,
                10,
                Token
            )
        );
        await transaction.CommitAsync(Token);
    }

    [Fact]
    public async Task InboxRetentionRefusesAFutureCutoffAndDeletesOnlyItsProducer()
    {
        var session = await OpenAsync();
        await ReceiveAsync(session, Incoming());
        await ProcessAsync(session, new SucceedingHandler());
        await Task.Delay(20, Token);

        await using var transaction = session.BeginTransaction(deferred: true);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("processedBefore", () =>
            SqliteInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                InboxTable,
                Subscription,
                Producer,
                DateTimeOffset.UtcNow.AddMinutes(5),
                10,
                Token
            )
        );
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddMilliseconds(-5);
        Assert.Equal(
            0,
            await SqliteInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                InboxTable,
                Subscription,
                "other",
                cutoff,
                10,
                Token
            )
        );
        Assert.Equal(
            0,
            await SqliteInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                InboxTable,
                "other",
                Producer,
                cutoff,
                10,
                Token
            )
        );
        Assert.Equal(
            1,
            await SqliteInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                InboxTable,
                Subscription,
                Producer,
                cutoff,
                10,
                Token
            )
        );
        await transaction.CommitAsync(Token);
    }

    private static OutgoingMessage Outgoing(string route) =>
        new(
            Guid.NewGuid(),
            route,
            "billing.invoiced",
            1,
            JsonSerializer.SerializeToElement(new { a = 1 })
        );

    private static IncomingMessage Incoming() => Incoming(Guid.NewGuid(), """{"a":1}""");

    private static IncomingMessage Incoming(Guid id, string payload) =>
        new(id, Producer, "orders.placed", 1, JsonElement.Parse(payload));

    private async Task<SqliteConnection> OpenAsync()
    {
        var session = new SqliteConnection(connection);
        opened.Add(session);
        await session.OpenAsync(Token);
        return session;
    }

    private async Task EnqueueAsync(params OutgoingMessage[] messages)
    {
        var outbox = new SqliteOutbox<SqliteStatementTests>(OutboxTable);
        var session = await OpenAsync();
        await using var transaction = session.BeginTransaction(deferred: true);
        foreach (var message in messages)
            await outbox.EnqueueAsync(transaction, message, Token);
        await transaction.CommitAsync(Token);
    }

    private static async Task DeadLetterAsync(SqliteConnection session, string code, int count)
    {
        var dispatcher = new SqliteOutboxDispatcher<SqliteStatementTests>(
            OutboxTable,
            new RecordingPublisher(fail: true),
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero),
            new DeadLetterOutbox(code)
        );
        for (int i = 0; i < count; i++)
            Assert.Equal(
                OutboxDispatchResult.FailureRecorded,
                await dispatcher.DispatchNextAsync(session, Token)
            );
    }

    // Stored times are Unix milliseconds and ids lowercase D text.
    private static async Task SetDeadLetteredAtAsync(
        SqliteConnection session,
        Guid messageId,
        long milliseconds
    )
    {
        await using var command = session.CreateCommand();
        command.CommandText =
            "UPDATE \"main\".\"billing\"\"outbox\" SET dead_lettered_at = @at WHERE message_id = @id";
        command.Parameters.AddWithValue("at", milliseconds);
        command.Parameters.AddWithValue("id", messageId.ToString("D"));
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
    }

    private static async Task ReceiveAsync(SqliteConnection session, IncomingMessage message)
    {
        await using var transaction = session.BeginTransaction(deferred: true);
        Assert.Equal(
            InboxReceiveResult.Queued,
            await new SqliteInbox<SqliteStatementTests>(InboxTable).ReceiveAsync(
                transaction,
                Subscription,
                message,
                Token
            )
        );
        await transaction.CommitAsync(Token);
    }

    private static async Task ProcessAsync(
        SqliteConnection session,
        IInboxHandler<SqliteStatementTests> handler
    )
    {
        var processor = new SqliteInboxProcessor<SqliteStatementTests>(
            InboxTable,
            new(TimeSpan.Zero),
            new DeadLetterInbox()
        );
        Assert.Equal(
            handler is FailingHandler
                ? InboxProcessingResult.FailureRecorded
                : InboxProcessingResult.Processed,
            await StepAsync(session, processor, handler)
        );
    }

    private static async Task<InboxProcessingResult> StepAsync(
        SqliteConnection session,
        SqliteInboxProcessor<SqliteStatementTests> processor,
        IInboxHandler<SqliteStatementTests> handler
    )
    {
        await using var transaction = session.BeginTransaction(deferred: true);
        var result = await processor.ProcessNextAsync(transaction, Subscription, handler, Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    private sealed class RecordingPublisher(bool fail = false) : IMessagePublisher
    {
        public List<Guid> Published { get; } = [];

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            if (fail)
                throw new InvalidOperationException("The broker refused the message.");
            Published.Add(message.MessageId);
            return Task.CompletedTask;
        }
    }

    private sealed class DeadLetterOutbox(string code) : IOutboxFailurePolicy<SqliteStatementTests>
    {
        public OutboxFailureDecision Decide(OutboxFailure failure) =>
            new OutboxFailureDecision.DeadLetter(code);
    }

    private sealed class DeadLetterInbox : IInboxFailurePolicy<SqliteStatementTests>
    {
        public InboxFailureDecision Decide(InboxFailure failure) =>
            new InboxFailureDecision.DeadLetter("dead");
    }

    private sealed class FailingHandler : IInboxHandler<SqliteStatementTests>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The handler failed.");
    }

    private sealed class SucceedingHandler : IInboxHandler<SqliteStatementTests>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
