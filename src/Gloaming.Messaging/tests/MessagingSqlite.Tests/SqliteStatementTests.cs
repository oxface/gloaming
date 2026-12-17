using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// SQLite statements the shared storage suite never runs: route selection, retry delays and the
// backlog's delayed count, dead-letter paging and redrive fences, retention cutoffs and scope, and
// the intake comparison that differs from PostgreSQL's. Each proof uses its own database file.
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

    // The claim filters destinations through json_each over the selected route keys: the older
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

    // Pages continue after the last (dead_lettered_at, message_id) position, filter by failure
    // code and stay inside the route.
    [Fact]
    public async Task DeadLetterPagesContinueAndFilterByFailureCode()
    {
        var coded = Enumerable.Range(0, 3).Select(_ => Outgoing("route.a")).ToArray();
        await EnqueueAsync(coded);
        var session = await OpenAsync();
        await DeadLetterAsync(session, "code.x", coded.Length);
        var other = Outgoing("route.a");
        await EnqueueAsync(other);
        await DeadLetterAsync(session, "code.y", 1);
        var store = new SqliteOutboxDeadLetters<SqliteStatementTests>(OutboxTable);

        await using var transaction = session.BeginTransaction(deferred: true);
        var first = await store.ListAsync(transaction, "route.a", new(2, "code.x"), Token);
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.NextCursor);
        var second = await store.ListAsync(
            transaction,
            "route.a",
            new(2, "code.x", first.NextCursor),
            Token
        );
        Assert.Null(second.NextCursor);
        Assert.Equal(
            coded.Select(m => m.MessageId).Order(),
            first.Items.Concat(second.Items).Select(item => item.MessageId).Order()
        );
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

    // The README's documented difference from PostgreSQL: intake compares json()-minified text, so
    // whitespace is equal and a different property order is a conflict.
    [Fact]
    public async Task IntakeTreatsWhitespaceAsEqualAndPropertyOrderAsAConflict()
    {
        Guid id = Guid.NewGuid();
        var session = await OpenAsync();
        var inbox = new SqliteInbox<SqliteStatementTests>(InboxTable);

        await using var transaction = session.BeginTransaction(deferred: true);
        Assert.Equal(
            InboxReceiveResult.Queued,
            await inbox.ReceiveAsync(
                transaction,
                Subscription,
                Incoming(id, """{"b":2,"a":1}"""),
                Token
            )
        );
        Assert.Equal(
            InboxReceiveResult.AlreadyReceived,
            await inbox.ReceiveAsync(
                transaction,
                Subscription,
                Incoming(id, """{ "b" : 2 ,  "a" : 1 }"""),
                Token
            )
        );
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            inbox.ReceiveAsync(transaction, Subscription, Incoming(id, """{"a":1,"b":2}"""), Token)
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
            _ => new DeadLetterInbox()
        );
        await using var transaction = session.BeginTransaction(deferred: true);
        var result = await processor.ProcessNextAsync(transaction, Subscription, handler, Token);
        Assert.Equal(
            handler is FailingHandler
                ? InboxProcessingResult.FailureRecorded
                : InboxProcessingResult.Processed,
            result
        );
        await transaction.CommitAsync(Token);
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
