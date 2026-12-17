using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Route, subscription and producer keys hold at most 200 UTF-16 code units on SQL Server, below
// the 256 that envelope admission accepts. A longer key is refused with an ArgumentException
// naming the parameter before any SQL, as admission refuses an envelope, never as a storage error.
public sealed class KeyLengthTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private const string Subscription = "billing";

    private static readonly string LongestRoute = new('r', 200);
    private static readonly string LongestSubscription = new('s', 200);
    private static readonly string LongestProducer = new('p', 200);
    private static readonly string TooLong = new('k', 201);

    private static readonly SqlServerOutbox<Billing> Outbox = new(SqlServerBilling.Outbox);
    private static readonly SqlServerInbox<Billing> Inbox = new(SqlServerBilling.Inbox);
    private static readonly OutboxDispatchOptions Dispatch = new(
        TimeSpan.FromSeconds(30),
        TimeSpan.Zero
    );

    private readonly List<SqlConnection> opened = [];
    private string connection = "";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed class Billing;

    public async ValueTask InitializeAsync()
    {
        var (created, reads) = await SqlServerBilling.CreateAsync(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
        connection = created;
        opened.Add(reads);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var each in opened)
            await each.DisposeAsync();
    }

    [Fact]
    public async Task KeysOfTwoHundredCharactersWorkEndToEnd()
    {
        var outgoing = Message(LongestRoute);
        await EnqueueAsync(outgoing);
        var publisher = new Publisher();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await new SqlServerOutboxDispatcher<Billing>(
                SqlServerBilling.Outbox,
                publisher,
                Dispatch with
                {
                    RouteKeys = [LongestRoute],
                }
            ).DispatchNextAsync(await OpenAsync(), Token)
        );
        Assert.Equal(outgoing.MessageId, Assert.Single(publisher.Published).MessageId);

        var incoming = Incoming(LongestProducer);
        var intake = await BeginAsync();
        Assert.Equal(
            InboxReceiveResult.Queued,
            await Inbox.ReceiveAsync(intake, LongestSubscription, incoming, Token)
        );
        await intake.CommitAsync(Token);

        var step = await BeginAsync();
        Assert.Equal(
            InboxProcessingResult.Processed,
            await new SqlServerInboxProcessor<Billing>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero)
            ).ProcessNextAsync(step, LongestSubscription, new Handler(), Token)
        );
        await step.CommitAsync(Token);

        var reading = await BeginAsync();
        Assert.Empty(
            (
                await new SqlServerInboxDeadLetters<Billing>(SqlServerBilling.Inbox).ListAsync(
                    reading,
                    LongestSubscription,
                    LongestProducer,
                    new(),
                    Token
                )
            ).Items
        );
        Assert.Equal(
            0L,
            (
                await SqlServerOutboxDiagnostics.ReadBacklogAsync(
                    reading,
                    SqlServerBilling.Outbox,
                    LongestRoute,
                    Token
                )
            ).Pending
        );
        await reading.CommitAsync(Token);
        Assert.Equal(
            1L,
            await CountAsync(
                "billing.inbox",
                "processed_at IS NOT NULL AND dead_lettered_at IS NULL"
            )
        );
    }

    // Admission accepts route and producer keys of these lengths; the tables don't hold them. A key
    // whose excess is trailing spaces, which SQL Server would truncate silently, is refused too.
    // Nothing is written and the caller's transaction stays usable, so the same transaction still
    // enqueues and receives an ordinary message.
    [Theory]
    [InlineData("route", 201, 'k')]
    [InlineData("route", 256, 'k')]
    [InlineData("route", 201, ' ')]
    [InlineData("producer", 201, 'k')]
    [InlineData("producer", 256, 'k')]
    [InlineData("producer", 201, ' ')]
    [InlineData("subscription", 201, 'k')]
    [InlineData("subscription", 256, 'k')]
    [InlineData("subscription", 201, ' ')]
    public async Task AKeyLongerThanTheTablesHoldIsRefusedAtEnqueueAndIntake(
        string entry,
        int length,
        char excess
    )
    {
        string key = new string('k', 200) + new string(excess, length - 200);
        var transaction = await BeginAsync();

        await (
            entry switch
            {
                "route" => RefusedAsync("message", () =>
                    Outbox.EnqueueAsync(transaction, Message(key), Token)
                ),
                "producer" => RefusedAsync("message", () =>
                    Inbox.ReceiveAsync(transaction, Subscription, Incoming(key), Token)
                ),
                _ => RefusedAsync("subscriptionKey", () =>
                    Inbox.ReceiveAsync(transaction, key, Incoming("orders"), Token)
                ),
            }
        );

        await Outbox.EnqueueAsync(transaction, Message("billing.invoiced"), Token);
        Assert.Equal(
            InboxReceiveResult.Queued,
            await Inbox.ReceiveAsync(transaction, Subscription, Incoming("orders"), Token)
        );
        await transaction.CommitAsync(Token);
        Assert.Equal(1L, await CountAsync("billing.[outbox]]messages]"));
        Assert.Equal(1L, await CountAsync("billing.inbox"));
    }

    [Fact]
    public async Task EveryOtherOperationRefusesAKeyLongerThanTheTablesHold()
    {
        var withLongRoute = Dispatch with { RouteKeys = ["billing.invoiced", TooLong] };
        Assert.Equal(
            "options",
            Assert
                .Throws<ArgumentException>(() =>
                    new SqlServerOutboxDispatcher<Billing>(
                        SqlServerBilling.Outbox,
                        new Publisher(),
                        withLongRoute
                    )
                )
                .ParamName
        );
        Assert.Equal(
            "options",
            Assert
                .Throws<ArgumentException>(() =>
                    new ServiceCollection().AddSqlServerOutboxDispatcher<Billing, Publisher>(
                        SqlServerBilling.Outbox,
                        withLongRoute
                    )
                )
                .ParamName
        );

        var transaction = await BeginAsync();
        var outboxDeadLetters = new SqlServerOutboxDeadLetters<Billing>(SqlServerBilling.Outbox);
        var inboxDeadLetters = new SqlServerInboxDeadLetters<Billing>(SqlServerBilling.Inbox);
        var id = Guid.NewGuid();
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-5);
        await RefusedAsync("subscriptionKey", () =>
            new SqlServerInboxProcessor<Billing>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero)
            ).ProcessNextAsync(transaction, TooLong, new Handler(), Token)
        );
        await RefusedAsync("routeKey", () =>
            outboxDeadLetters.ListAsync(transaction, TooLong, new(), Token)
        );
        await RefusedAsync("routeKey", () =>
            outboxDeadLetters.GetAsync(transaction, TooLong, id, Token)
        );
        await RefusedAsync("routeKey", () =>
            outboxDeadLetters.RetryAsync(transaction, TooLong, id, 0, Token)
        );
        foreach (var (subscription, producer, name) in Lanes())
        {
            await RefusedAsync(name, () =>
                inboxDeadLetters.ListAsync(transaction, subscription, producer, new(), Token)
            );
            await RefusedAsync(name, () =>
                inboxDeadLetters.GetAsync(transaction, subscription, producer, id, Token)
            );
            await RefusedAsync(name, () =>
                inboxDeadLetters.RetryAsync(
                    transaction,
                    subscription,
                    producer,
                    id,
                    Guid.NewGuid(),
                    0,
                    Token
                )
            );
            await RefusedAsync(name, () =>
                SqlServerInboxRetention.DeleteProcessedBatchAsync(
                    transaction,
                    SqlServerBilling.Inbox,
                    subscription,
                    producer,
                    cutoff,
                    10,
                    Token
                )
            );
        }

        await RefusedAsync("routeKey", () =>
            SqlServerOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                SqlServerBilling.Outbox,
                TooLong,
                Token
            )
        );
        await RefusedAsync("routeKey", () =>
            SqlServerOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                SqlServerBilling.Outbox,
                TooLong,
                cutoff,
                10,
                Token
            )
        );
        await transaction.RollbackAsync(Token);
    }

    // A handler that enqueues to an over-long route fails with the refusal, not a storage error, so
    // the subscription's failure policy can dead-letter it as the message's fault at once.
    [Fact]
    public async Task AFailurePolicySeesAnOverLongRouteAsTheMessagesFault()
    {
        var receiving = await BeginAsync();
        Assert.Equal(
            InboxReceiveResult.Queued,
            await Inbox.ReceiveAsync(receiving, Subscription, Incoming("orders"), Token)
        );
        await receiving.CommitAsync(Token);

        var policy = new ClassifyingPolicy();
        var step = await BeginAsync();
        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await new SqlServerInboxProcessor<Billing>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero),
                _ => policy
            ).ProcessNextAsync(step, Subscription, new ForwardingHandler(TooLong), Token)
        );
        await step.CommitAsync(Token);

        var failure = Assert.Single(policy.Seen);
        Assert.Equal(typeof(ArgumentException), failure.GetType());
        Assert.Equal(
            1L,
            await CountAsync(
                "billing.inbox",
                "dead_lettered_at IS NOT NULL AND last_failure_code = 'billing.invalid-message'"
            )
        );
        Assert.Equal(0L, await CountAsync("billing.[outbox]]messages]"));
    }

    private static IEnumerable<(string Subscription, string Producer, string Name)> Lanes() =>
        [(TooLong, "orders", "subscriptionKey"), (Subscription, TooLong, "producerKey")];

    // The exact refusal, or a failure message naming what was thrown instead (for a SqlException,
    // its error number).
    private static async Task RefusedAsync(string paramName, Func<Task> operation)
    {
        var failure = await Record.ExceptionAsync(operation);
        Assert.True(
            failure?.GetType() == typeof(ArgumentException)
                && ((ArgumentException)failure).ParamName == paramName,
            failure switch
            {
                null => "Nothing was thrown.",
                SqlException sql => $"SqlException {sql.Number}: {sql.Message}",
                _ => $"{failure.GetType().Name} ({(failure as ArgumentException)?.ParamName}): "
                    + failure.Message,
            }
        );
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var session = new SqlConnection(connection);
        opened.Add(session);
        await session.OpenAsync(Token);
        return session;
    }

    private async Task<DbTransaction> BeginAsync() =>
        await (await OpenAsync()).BeginTransactionAsync(IsolationLevel.ReadCommitted, Token);

    private async Task EnqueueAsync(OutgoingMessage message)
    {
        var transaction = await BeginAsync();
        await Outbox.EnqueueAsync(transaction, message, Token);
        await transaction.CommitAsync(Token);
    }

    // Only fixed table names and predicates from this file are concatenated.
    private async Task<long> CountAsync(string table, string? where = null)
    {
        var session = await OpenAsync();
        await using var command = session.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM " + table + (where is null ? "" : " WHERE " + where);
        return (int)(await command.ExecuteScalarAsync(Token))!;
    }

    private static OutgoingMessage Message(string route) =>
        new(
            Guid.NewGuid(),
            route,
            "billing.invoiced",
            1,
            JsonSerializer.SerializeToElement(new { amount = 7 })
        );

    private static IncomingMessage Incoming(string producer) =>
        new(
            Guid.NewGuid(),
            producer,
            "orders.placed",
            1,
            JsonSerializer.SerializeToElement(new { amount = 7 })
        );

    private sealed class Publisher : IMessagePublisher
    {
        public List<OutgoingMessage> Published { get; } = [];

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            Published.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class Handler : IInboxHandler<Billing>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    // Forwards the delivery to a route through the outbox on the processing transaction.
    private sealed class ForwardingHandler(string route) : IInboxHandler<Billing>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            Outbox.EnqueueAsync(delivery.Transaction, Message(route), cancellationToken);
    }

    // Dead-letters what the message caused; retries anything else, such as a storage outage.
    private sealed class ClassifyingPolicy : IInboxFailurePolicy<Billing>
    {
        public List<Exception> Seen { get; } = [];

        public InboxFailureDecision Decide(InboxFailure failure)
        {
            Seen.Add(failure.Exception);
            return failure.Exception is ArgumentException
                ? new InboxFailureDecision.DeadLetter("billing.invalid-message")
                : new InboxFailureDecision.RetryAfter(TimeSpan.FromMinutes(1), "billing.storage");
        }
    }
}
