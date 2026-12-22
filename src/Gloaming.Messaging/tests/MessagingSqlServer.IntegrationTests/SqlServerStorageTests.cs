using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// What SQL Server storage adds to the shared behaviour suite: its locking intake, its key, time and
// identifier rules, route selection and backlog SQL, and the documented differences from PostgreSQL.
public sealed class SqlServerStorageTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private const string Route = "billing.invoiced";
    private const string Subscription = "billing";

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentIntakeOfOneIdentityWaitsForTheFirstWithoutAUniqueViolation(
        bool firstCommits
    )
    {
        var message = Incoming();
        var first = await BeginAsync();
        Assert.Equal(
            InboxReceiveResult.Queued,
            await Inbox.ReceiveAsync(first, Subscription, message, Token)
        );

        var second = await BeginAsync();
        var waiting = Inbox.ReceiveAsync(second, Subscription, message, Token);
        await WaitForBlockedSessionAsync();
        Assert.False(waiting.IsCompleted);

        if (firstCommits)
            await first.CommitAsync(Token);
        else
            await first.RollbackAsync(Token);

        Assert.Equal(
            firstCommits ? InboxReceiveResult.AlreadyReceived : InboxReceiveResult.Queued,
            await waiting.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        await second.CommitAsync(Token);
        Assert.Equal(1L, await CountAsync("billing.inbox"));
    }

    // Completion and failure accounting are fenced by the lease token alone. With
    // READ_COMMITTED_SNAPSHOT on, a finishing statement that waits on another transaction's lock
    // while the lease expires must evaluate the token on the row that transaction commits, not on
    // the version current when it started: a successor's claim fences the outcome, a plain lock
    // holder does not.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FinishingThatWaitsOutTheLeaseIsFencedOnlyByASuccessorsClaim(
        bool publicationFails,
        bool successorClaims
    )
    {
        var message = Message();
        await EnqueueAsync(message);
        DbTransaction? held = null;
        Guid? successorToken = null;
        var publisher = new HoldingPublisher(
            async () =>
            {
                held = await BeginAsync();
                await using var command = held.Connection!.CreateCommand();
                command.Transaction = held;
                command.CommandText = successorClaims
                    ? """
                        UPDATE billing.[outbox]]messages]
                        SET lease_token = NEWID(), lease_until = DATEADD(minute, 1, SYSDATETIMEOFFSET()),
                            attempts = attempts + 1, revision = revision + 1
                        OUTPUT inserted.lease_token
                        WHERE message_id = @id
                        """
                    : "SELECT message_id FROM billing.[outbox]]messages] WITH (UPDLOCK, ROWLOCK) WHERE message_id = @id";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "id";
                parameter.Value = message.MessageId;
                command.Parameters.Add(parameter);
                object? value = await command.ExecuteScalarAsync(Token);
                if (successorClaims)
                    successorToken = (Guid)value!;
            },
            publicationFails
        );
        var attempt = new SqlServerOutboxDispatcher<Billing>(
            SqlServerBilling.Outbox,
            publisher,
            new(TimeSpan.FromSeconds(2), TimeSpan.Zero),
            new FixedPolicy(new OutboxFailureDecision.DeadLetter("billing.refused"))
        ).DispatchNextAsync(await OpenAsync(), Token);
        try
        {
            await WaitForBlockedSessionAsync();
            await WaitForExpiredLeaseAsync();
            Assert.False(attempt.IsCompleted);
            await held!.CommitAsync(Token);
            Assert.Equal(
                successorClaims ? OutboxDispatchResult.ClaimLost
                    : publicationFails ? OutboxDispatchResult.FailureRecorded
                    : OutboxDispatchResult.Published,
                await attempt.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
        }
        finally
        {
            if (held is not null)
                await held.DisposeAsync();
        }

        Assert.Equal(
            1L,
            await CountAsync(
                "billing.[outbox]]messages]",
                successorClaims
                        ? "attempts = 2 AND failure_count = 0 AND dispatched_at IS NULL AND dead_lettered_at IS NULL"
                    : publicationFails
                        ? "attempts = 1 AND failure_count = 1 AND dead_lettered_at IS NOT NULL AND lease_token IS NULL"
                    : "attempts = 1 AND failure_count = 0 AND dispatched_at IS NOT NULL AND lease_token IS NULL"
            )
        );
        if (successorClaims)
            Assert.Equal(
                successorToken,
                await ScalarAsync<Guid>(
                    "SELECT lease_token FROM billing.[outbox]]messages] WHERE message_id = @id",
                    message.MessageId
                )
            );
    }

    // Documented limit: the key-range locks intake holds until commit can deadlock two
    // transactions that each take intakes of distinct identities in crossing key gaps.
    [Fact]
    public async Task IntakesOfDistinctIdentitiesInCrossingKeyGapsCanDeadlock()
    {
        // Producer keys order the identities: retained p100 and p200 bound the gaps.
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(Incoming(producer: "p100")));
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(Incoming(producer: "p200")));

        var first = await BeginAsync();
        var second = await BeginAsync();
        Assert.Equal(
            InboxReceiveResult.Queued,
            await Inbox.ReceiveAsync(first, Subscription, Incoming(producer: "p050"), Token)
        );
        Assert.Equal(
            InboxReceiveResult.Queued,
            await Inbox.ReceiveAsync(second, Subscription, Incoming(producer: "p150"), Token)
        );

        // Each now intakes into the gap the other holds.
        var firstWaiting = Inbox.ReceiveAsync(
            first,
            Subscription,
            Incoming(producer: "p160"),
            Token
        );
        await WaitForBlockedSessionAsync();
        Assert.False(firstWaiting.IsCompleted);
        var secondWaiting = Inbox.ReceiveAsync(
            second,
            Subscription,
            Incoming(producer: "p060"),
            Token
        );

        var outcomes = new List<(DbTransaction Transaction, SqlException? Failure)>();
        foreach (
            var (transaction, waiting) in new[] { (first, firstWaiting), (second, secondWaiting) }
        )
        {
            try
            {
                Assert.Equal(
                    InboxReceiveResult.Queued,
                    await waiting.WaitAsync(TimeSpan.FromSeconds(30), Token)
                );
                outcomes.Add((transaction, null));
            }
            catch (SqlException failure)
            {
                outcomes.Add((transaction, failure));
            }
        }

        var victim = Assert.Single(outcomes, outcome => outcome.Failure is not null);
        Assert.Equal(1205, victim.Failure!.Number);
        await Assert
            .Single(outcomes, outcome => outcome.Failure is null)
            .Transaction.CommitAsync(Token);
        await victim.Transaction.DisposeAsync();

        // The survivor's two intakes commit beside the retained rows; the victim's roll back.
        Assert.Equal(4L, await CountAsync("billing.inbox"));
    }

    // Keys compare under a binary collation, so keys that differ only in case are two identities,
    // as on PostgreSQL and SQLite. Trailing spaces, which = ignores under every collation, never
    // reach the table: the shared key rule refuses them.
    [Fact]
    public async Task KeysThatDifferOnlyInCaseAreDistinctIdentities()
    {
        var original = Incoming();
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(original));

        var otherCase = Incoming(producer: "Orders", id: original.MessageId);
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(otherCase));
        Assert.Equal(2L, await CountAsync("billing.inbox"));
    }

    // Documented limit: an error that SQL Server ends the whole transaction for leaves no savepoint,
    // so the failure is not charged and the delivery stays pending for the next step.
    [Fact]
    public async Task AHandlerErrorThatEndsTheTransactionIsNotCharged()
    {
        var message = Incoming();
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(message));

        var step = await BeginAsync();
        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            new SqlServerInboxProcessor<Billing>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero)
            ).ProcessNextAsync(step, Subscription, new AbortingHandler(), Token)
        );
        Assert.IsType<SqlException>(failure.ProcessingFailure);
        await step.DisposeAsync();

        Assert.Equal(
            1L,
            await CountAsync(
                "billing.inbox",
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0"
            )
        );
        Assert.Equal(0L, await CountAsync("billing.invoices"));
    }

    // SqlClient runs a command on an ended transaction in autocommit, so the step itself must
    // refuse a handler that ends the transaction and returns.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHandlerThatEndsTheTransactionLeavesTheDeliveryPending(bool commit)
    {
        var message = Incoming();
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(message));

        var step = await BeginAsync();
        var handler = new HoldingHandler(async delivery =>
        {
            await ExecuteOnAsync(
                delivery.Transaction,
                "INSERT INTO billing.invoices (id) VALUES (NEWID())"
            );
            if (commit)
                await delivery.Transaction.CommitAsync(Token);
            else
                await delivery.Transaction.RollbackAsync(Token);
        });
        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            new SqlServerInboxProcessor<Billing>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero)
            ).ProcessNextAsync(step, Subscription, handler, Token)
        );
        Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        await step.DisposeAsync();

        Assert.Equal(
            1L,
            await CountAsync(
                "billing.inbox",
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0"
            )
        );
        Assert.Equal(commit ? 1L : 0L, await CountAsync("billing.invoices"));
    }

    [Fact]
    public async Task ASelectedRouteClaimsOnlyItsOwnMessages()
    {
        var other = Message(route: "billing.refunded");
        var selected = Message();
        await EnqueueAsync(other);
        await EnqueueAsync(selected);

        var publisher = new Publisher();
        var dispatcher = new SqlServerOutboxDispatcher<Billing>(
            SqlServerBilling.Outbox,
            publisher,
            Dispatch with
            {
                RouteKeys = [Route, "billing.cancelled"],
            }
        );
        var dispatch = await OpenAsync();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(dispatch, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(dispatch, Token)
        );
        Assert.Equal(selected.MessageId, Assert.Single(publisher.Published).MessageId);
    }

    // A claim that keeps update locks on rows it only read hides them from the other workers, which
    // then find no work. Two plans did that: one that sorts, which SQL Server chose at random while
    // it created a new table's statistics, and one that tests a selection of 16 or more routes
    // above the index read. Here a claim is held open in each case and another dispatcher, for the
    // backlog's own route, must still claim the next message.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(16)]
    [InlineData(200)]
    public async Task AnOpenClaimHidesNoOtherMessage(int selectedRoutes)
    {
        const string backlogRoute = "billing.refunded";
        const int rows = 200;
        // The statistics make reading the pending index in order look expensive every time: they
        // say that all rows are leased and that the index is far larger than the table.
        await DefineAsync(
            $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            INSERT INTO billing.[outbox]]messages] (message_id, route_key, message_name, schema_version, payload, attempts, lease_token, lease_until)
            SELECT NEWID(), N'{backlogRoute}', N'{backlogRoute}', 1, N'7', 0, NEWID(), '2999-01-01'
            FROM (SELECT TOP ({rows}) 1 AS n FROM sys.all_objects) AS rows;
            CREATE STATISTICS leases ON billing.[outbox]]messages] (lease_until) WITH FULLSCAN;
            UPDATE STATISTICS billing.[outbox]]messages] WITH FULLSCAN;
            UPDATE STATISTICS billing.[outbox]]messages] [ix_pending] WITH ROWCOUNT = {rows}, PAGECOUNT = 10000;
            UPDATE billing.[outbox]]messages] SET lease_token = NULL, lease_until = NULL;
            """
        );
        // The held claim takes this message: the only one of its routes, behind the whole backlog,
        // or without a selection the first in the queue.
        var taken = Message();
        await EnqueueAsync(taken);
        if (selectedRoutes == 0)
            await ExecuteAsync(
                "UPDATE billing.[outbox]]messages] SET available_at = DATEADD(hour, -1, available_at) WHERE message_id = @id",
                taken.MessageId
            );

        // A shared lock on the message's pending index entry lets the claim read it and stops the
        // claim when it writes, with every lock it keeps still held.
        await using var gate = await BeginAsync();
        await using (var command = gate.Connection!.CreateCommand())
        {
            command.Transaction = gate;
            command.CommandText = """
                SELECT message_id FROM billing.[outbox]]messages] WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK(ix_pending(available_at)))
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND message_id = @id
                    AND available_at = @available
                """;
            command.Parameters.Add(new SqlParameter("id", taken.MessageId));
            command.Parameters.Add(
                new SqlParameter(
                    "available",
                    await ScalarAsync<DateTimeOffset>(
                        "SELECT available_at FROM billing.[outbox]]messages] WHERE message_id = @id",
                        taken.MessageId
                    )
                )
            );
            Assert.Equal(taken.MessageId, await command.ExecuteScalarAsync(Token));
        }

        var first = new Publisher();
        var claiming = await OpenAsync();
        var held = new SqlServerOutboxDispatcher<Billing>(
            SqlServerBilling.Outbox,
            first,
            Dispatch with
            {
                RouteKeys =
                    selectedRoutes == 0
                        ? null
                        :
                        [
                            .. Enumerable
                                .Range(1, selectedRoutes - 1)
                                .Select(index => $"billing.unused.{index}"),
                            Route,
                        ],
            }
        ).DispatchNextAsync(claiming, Token);
        try
        {
            await WaitForBlockedSessionAsync();
            // The keys the claim holds in either index; the one it waits for is not granted.
            Assert.InRange(
                await ScalarAsync<int>(
                    $"""
                    SELECT COUNT(*) FROM sys.dm_tran_locks
                    WHERE request_session_id = {claiming.ServerProcessId}
                        AND resource_type = 'KEY' AND request_status = 'GRANT'
                    """,
                    null
                ),
                1,
                3
            );

            var second = new Publisher();
            var another = new SqlServerOutboxDispatcher<Billing>(
                SqlServerBilling.Outbox,
                second,
                Dispatch with
                {
                    RouteKeys = [backlogRoute],
                }
            );
            Assert.Equal(
                OutboxDispatchResult.Published,
                await another
                    .DispatchNextAsync(await OpenAsync(), Token)
                    .WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.Equal(backlogRoute, Assert.Single(second.Published).RouteKey);
        }
        finally
        {
            await gate.RollbackAsync(Token);
        }

        Assert.Equal(
            OutboxDispatchResult.Published,
            await held.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(taken.MessageId, Assert.Single(first.Published).MessageId);
    }

    // A claim locks its row only after it read the pending index, so the row can change in between:
    // most importantly, another worker can claim it. The claim must check the row again once it
    // holds the lock, and take the next one. Each case changes one of the conditions it checks.
    [Theory]
    [InlineData("lease_token = NEWID(), lease_until = '2999-01-01', attempts = 1")]
    [InlineData("dispatched_at = SYSDATETIMEOFFSET(), attempts = 1")]
    [InlineData("available_at = '2999-01-01'")]
    [InlineData(
        "dead_lettered_at = SYSDATETIMEOFFSET(), attempts = 1, failure_count = 1, failures_since_redrive = 1, last_failed_at = SYSDATETIMEOFFSET(), last_failure_code = N'failed'"
    )]
    public async Task AClaimSkipsARowThatChangedAfterItReadTheIndex(string change)
    {
        // With 200 routes, a tenth of 3,000 rows selected and current statistics, SQL Server reads
        // the whole index before it locks a row. If it ever read row by row instead, the change
        // below would wait for the claim and fail on its lock timeout.
        await DefineAsync(
            $"""
            INSERT INTO billing.[outbox]]messages] (message_id, route_key, message_name, schema_version, payload, attempts, available_at)
            SELECT NEWID(), CASE WHEN n % 10 = 1 THEN N'{Route}' ELSE N'billing.refunded' END, N'{Route}', 1, N'7', 0,
                DATEADD(second, n - 4000, SYSDATETIMEOFFSET())
            FROM (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
            UPDATE STATISTICS billing.[outbox]]messages] WITH FULLSCAN;
            """
        );
        const string inOrder =
            $"SELECT message_id FROM billing.[outbox]]messages] WHERE route_key = N'{Route}' ORDER BY available_at OFFSET ";
        var changed = await ScalarAsync<Guid>(inOrder + "0 ROWS FETCH NEXT 1 ROWS ONLY", null);
        var next = await ScalarAsync<Guid>(inOrder + "1 ROWS FETCH NEXT 1 ROWS ONLY", null);

        // Page locks on the clustered index leave the pending index readable and stop the claim at
        // its row lock: with ROWLOCK, READPAST skips locked rows but waits for locked pages.
        await using var gate = await BeginAsync();
        await ExecuteOnAsync(
            gate,
            "SET LOCK_TIMEOUT 5000; DECLARE @rows int; SELECT @rows = COUNT(payload) FROM billing.[outbox]]messages] WITH (XLOCK, PAGLOCK, INDEX(1))"
        );
        var publisher = new Publisher();
        var claiming = new SqlServerOutboxDispatcher<Billing>(
            SqlServerBilling.Outbox,
            publisher,
            Dispatch with
            {
                RouteKeys =
                [
                    Route,
                    .. Enumerable.Range(1, 199).Select(index => $"billing.unused.{index}"),
                ],
            }
        ).DispatchNextAsync(await OpenAsync(), Token);
        await WaitForBlockedSessionAsync();
        await ExecuteOnAsync(
            gate,
            $"UPDATE billing.[outbox]]messages] SET {change} WHERE message_id = '{changed}'"
        );
        await gate.CommitAsync(Token);

        Assert.Equal(
            OutboxDispatchResult.Published,
            await claiming.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(next, Assert.Single(publisher.Published).MessageId);
    }

    [Fact]
    public async Task BacklogCountsEachStateAtOneClockTimeAndRetryDelaysAreExact()
    {
        var deadLettered = Message();
        var delayed = Message();
        var leased = Message();
        var eligible = Message();
        foreach (var message in new[] { deadLettered, delayed, leased, eligible })
            await EnqueueAsync(message);

        var dispatch = await OpenAsync();
        await new SqlServerOutboxDispatcher<Billing>(
            SqlServerBilling.Outbox,
            new Publisher { Failing = true },
            Dispatch,
            new FixedPolicy(new OutboxFailureDecision.DeadLetter("billing.refused"))
        ).DispatchNextAsync(dispatch, Token);

        // Whole days, milliseconds and the remaining ticks each reach the stored time.
        var delay = new TimeSpan(1, 2, 3, 4, 567) + TimeSpan.FromTicks(89);
        await new SqlServerOutboxDispatcher<Billing>(
            SqlServerBilling.Outbox,
            new Publisher { Failing = true },
            Dispatch,
            new FixedPolicy(new OutboxFailureDecision.RetryAfter(delay, "billing.later"))
        ).DispatchNextAsync(dispatch, Token);

        await ExecuteAsync(
            """
            UPDATE billing.[outbox]]messages]
            SET lease_token = NEWID(), lease_until = DATEADD(minute, 5, SYSDATETIMEOFFSET()), attempts = 1
            WHERE message_id = @id
            """,
            leased.MessageId
        );

        Assert.Equal(
            delay,
            await ScalarAsync<DateTimeOffset>(
                "SELECT available_at FROM billing.[outbox]]messages] WHERE message_id = @id",
                delayed.MessageId
            )
                - await ScalarAsync<DateTimeOffset>(
                    "SELECT last_failed_at FROM billing.[outbox]]messages] WHERE message_id = @id",
                    delayed.MessageId
                )
        );

        var reading = await BeginAsync();
        var backlog = await SqlServerOutboxDiagnostics.ReadBacklogAsync(
            reading,
            SqlServerBilling.Outbox,
            Route,
            Token
        );
        await reading.CommitAsync(Token);
        Assert.Equal(
            (3L, 1L, 1L, 1L, 1L),
            (
                backlog.Pending,
                backlog.Eligible,
                backlog.Delayed,
                backlog.Leased,
                backlog.DeadLetters
            )
        );
        Assert.Equal(TimeSpan.Zero, backlog.ObservedAt.Offset);
        Assert.NotNull(backlog.OldestEligibleAge);
        Assert.True(backlog.OldestEligibleAge >= TimeSpan.Zero);
    }

    [Fact]
    public async Task UnreadableRetainedEnvelopesAreDeadLetteredWithoutReachingAPublisherOrHandler()
    {
        var outgoing = Message();
        await EnqueueAsync(outgoing);
        var incoming = Incoming();
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(incoming));
        // Current admission rejects NUL in a message name; another writer stored one.
        await ExecuteAsync(
            "UPDATE billing.[outbox]]messages] SET message_name = N'billing' + NCHAR(0) WHERE message_id = @id",
            outgoing.MessageId
        );
        await ExecuteAsync(
            "UPDATE billing.inbox SET message_name = N'orders' + NCHAR(0) WHERE message_id = @id",
            incoming.MessageId
        );

        var publisher = new Publisher();
        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await new SqlServerOutboxDispatcher<Billing>(
                SqlServerBilling.Outbox,
                publisher,
                Dispatch
            ).DispatchNextAsync(await OpenAsync(), Token)
        );
        Assert.Empty(publisher.Published);

        var step = await BeginAsync();
        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await new SqlServerInboxProcessor<Billing>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero)
            ).ProcessNextAsync(step, Subscription, new AbortingHandler(), Token)
        );
        await step.CommitAsync(Token);

        Assert.Equal(
            1L,
            await CountAsync(
                "billing.[outbox]]messages]",
                $"dead_lettered_at IS NOT NULL AND last_failure_code = '{MessagingFailureCodes.MaterializationFailed}'"
            )
        );
        Assert.Equal(
            1L,
            await CountAsync(
                "billing.inbox",
                $"dead_lettered_at IS NOT NULL AND last_failure_code = '{MessagingFailureCodes.MaterializationFailed}'"
            )
        );
    }

    // A step holds its locks for as long as the handler runs, so every other delivery it locks waits
    // for that handler. A plan that sorts did that to the whole backlog; from some thousand rows SQL
    // Server then locks the table instead. False statistics make the ordered read look expensive, so
    // that SQL Server picks such a plan if it has one. With a pending index that looks large, it
    // reads through the primary key unless the statement names the index; with a table that looks
    // large, it sorts for the lookups that an index without the included columns needs. The last
    // case has an index in another key order, which every plan has to sort, and in parallel if the
    // statement allows it.
    [Theory]
    [InlineData(false, "[ix_pending] WITH ROWCOUNT = 10000, PAGECOUNT = 100000")]
    [InlineData(false, "WITH ROWCOUNT = 50000000, PAGECOUNT = 5000000")]
    [InlineData(true, "[ix_pending] WITH ROWCOUNT = 10000, PAGECOUNT = 100000")]
    public async Task AnOpenStepHidesNoOtherDelivery(bool indexOutOfOrder, string statistics)
    {
        if (indexOutOfOrder)
            await DefineAsync(PendingIndexOutOfOrder);
        await DefineAsync(
            $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            SELECT N'{Subscription}', N'orders', NEWID(), N'orders.placed', 1, N'7', at, at
            FROM (SELECT TOP (10000) DATEADD(second, ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 11000, SYSDATETIMEOFFSET()) AS at
                FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
            UPDATE STATISTICS billing.inbox WITH FULLSCAN;
            UPDATE STATISTICS billing.inbox {statistics};
            """
        );
        const string inOrder = "SELECT message_id FROM billing.inbox ORDER BY available_at OFFSET ";
        var first = await ScalarAsync<Guid>(inOrder + "0 ROWS FETCH NEXT 1 ROWS ONLY", null);
        var second = await ScalarAsync<Guid>(inOrder + "1 ROWS FETCH NEXT 1 ROWS ONLY", null);

        await AssertTwoOpenStepsAsync(first, second);
    }

    // Deliveries stored by one statement share a received_at. A step that finds its row by that time
    // alone passes all of them and keeps an intent lock on each page, and from some thousand pages
    // SQL Server locks the table instead. Here every delivery fills a page, and the two that are due
    // first were stored last, behind all the others.
    [Fact]
    public async Task AnOpenStepHidesNoDeliveryThatArrivedAtTheSameTime()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await DefineAsync(
            $"""
            DECLARE @at datetimeoffset(7) = DATEADD(hour, -1, SYSDATETIMEOFFSET());
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            SELECT TOP (7000) N'{Subscription}', N'orders', NEWID(), N'orders.placed', 1, N'"' + REPLICATE(N'a', 3000) + N'"', @at, @at
            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            VALUES (N'{Subscription}', N'orders', '{first}', N'orders.placed', 1, N'7', @at, DATEADD(hour, -2, @at));
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            VALUES (N'{Subscription}', N'orders', '{second}', N'orders.placed', 1, N'7', @at, DATEADD(hour, -1, @at));
            """
        );

        await AssertTwoOpenStepsAsync(first, second);
    }

    // The step locks a delivery only after it read the pending index, so it checks the delivery again
    // once it holds the lock. Each case changes one of the conditions in between. The index in another
    // key order opens that gap: the step reads all of it and sorts before it locks. With the shipped
    // index the step still has the entry locked while it locks the row, and no change fits between.
    [Theory]
    [InlineData("processed_at = SYSDATETIMEOFFSET()")]
    [InlineData("available_at = '2999-01-01'")]
    [InlineData(
        "dead_lettered_at = SYSDATETIMEOFFSET(), failure_count = 1, failures_since_redrive = 1, last_failed_at = SYSDATETIMEOFFSET(), last_failure_code = N'failed'"
    )]
    public async Task AStepSkipsADeliveryThatChangedAfterItReadTheIndex(string change)
    {
        await DefineAsync(PendingIndexOutOfOrder);
        var changed = Incoming();
        var next = Incoming();
        await ReceiveAsync(changed);
        await ReceiveAsync(next);
        await MakeFirstAsync(changed);

        // Page locks on the clustered index leave the pending index readable and stop the step at its
        // row lock: with ROWLOCK, READPAST skips locked rows but waits for locked pages.
        await using var gate = await BeginAsync();
        await ExecuteOnAsync(
            gate,
            "SET LOCK_TIMEOUT 5000; DECLARE @rows int; SELECT @rows = COUNT(payload) FROM billing.inbox WITH (XLOCK, PAGLOCK, INDEX(1))"
        );
        var handled = new List<Guid>();
        (int Rows, int Pages) held = default;
        var step = ProcessAsync(async delivery =>
        {
            handled.Add(delivery.Message.MessageId);
            held = await HeldInboxLocksAsync(delivery.Transaction);
        });
        await WaitForBlockedSessionAsync();
        await ExecuteOnAsync(
            gate,
            $"UPDATE billing.inbox SET {change} WHERE message_id = '{changed.MessageId}'"
        );
        await gate.CommitAsync(Token);

        Assert.Equal(
            InboxProcessingResult.Processed,
            await step.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(next.MessageId, Assert.Single(handled));
        Assert.Equal(1, held.Rows);
    }

    // Operations that must not wait for a running handler, on the plans SQL Server chooses for these
    // rows. Intake needs the step to stay off the primary key: it locks the key range up to the next
    // identity, so a step that locked its own there would stop a redelivery and a new identity just
    // before it. The README names the cases that do wait.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OtherOperationsCompleteWhileAStepIsOpen(bool readCommittedSnapshot)
    {
        if (!readCommittedSnapshot)
        {
            var (created, reads) = await SqlServerBilling.CreateAsync(sqlServer, false, Token);
            connection = created;
            opened.Add(reads);
        }

        // The held identity's only neighbours: "order" is stored beside the open step and sorts just
        // before it, and every other identity sorts after it.
        const string after = "payments";
        var processed = Incoming(producer: after);
        await ReceiveAsync(processed);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(_ => Task.CompletedTask));
        var cutoff = await CutoffAfterCompletedWorkAsync();
        var deadLettered = Incoming(producer: after);
        await ReceiveAsync(deadLettered);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await FailAsync());
        var receipt = await ScalarAsync<Guid>(
            "SELECT receipt_id FROM billing.inbox WHERE message_id = @id",
            deadLettered.MessageId
        );
        var other = Incoming(producer: after);
        await ReceiveAsync(other);
        var held = Incoming();
        await ReceiveAsync(held);
        await MakeFirstAsync(held);

        async Task RunTheOthersAsync(InboxDelivery delivery)
        {
            Assert.Equal(held.MessageId, delivery.Message.MessageId);
            Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(held));
            Assert.Equal(
                InboxReceiveResult.Queued,
                await ReceiveAsync(Incoming(producer: "order"))
            );
            Assert.Equal(InboxProcessingResult.FailureRecorded, await FailAsync());
            Assert.Equal(
                InboxRetryResult.Retried,
                await InTransactionAsync(await OpenAsync(), transaction =>
                    new SqlServerInboxDeadLetters<Billing>(SqlServerBilling.Inbox).RetryAsync(
                        transaction,
                        Subscription,
                        deadLettered.ProducerKey,
                        deadLettered.MessageId,
                        receipt,
                        1,
                        Token
                    )
                )
            );
            Assert.Equal(
                1,
                await InTransactionAsync(await OpenAsync(), transaction =>
                    SqlServerInboxRetention.DeleteProcessedBatchAsync(
                        transaction,
                        SqlServerBilling.Inbox,
                        Subscription,
                        processed.ProducerKey,
                        cutoff,
                        10,
                        Token
                    )
                )
            );
        }

        Assert.Equal(
            InboxProcessingResult.Processed,
            await ProcessAsync(delivery =>
                RunTheOthersAsync(delivery).WaitAsync(TimeSpan.FromSeconds(10), Token)
            )
        );
    }

    [Fact]
    public async Task OperationsThatDependOnReadCommittedRefuseAnotherIsolationLevel()
    {
        var session = await OpenAsync();
        await using var serializable = await session.BeginTransactionAsync(
            IsolationLevel.Serializable,
            Token
        );
        foreach (
            (string operation, Func<Task> call) in new (string, Func<Task>)[]
            {
                ("Inbox intake", () =>
                    Inbox.ReceiveAsync(serializable, Subscription, Incoming(), Token)
                ),
                ("Inbox processing", () =>
                    new SqlServerInboxProcessor<Billing>(
                        SqlServerBilling.Inbox,
                        new(TimeSpan.Zero)
                    ).ProcessNextAsync(serializable, Subscription, new AbortingHandler(), Token)
                ),
                ("Outbox diagnostics", () =>
                    SqlServerOutboxDiagnostics.ReadBacklogAsync(
                        serializable,
                        SqlServerBilling.Outbox,
                        Route,
                        Token
                    )
                ),
            }
        )
            Assert.Equal(
                $"{operation} requires the caller's open ReadCommitted transaction without an ambient transaction.",
                (await Assert.ThrowsAsync<InvalidOperationException>(call)).Message
            );

        // Enqueue keeps the caller's isolation level.
        await Outbox.EnqueueAsync(serializable, Message(), Token);
        await serializable.CommitAsync(Token);
    }

    [Fact]
    public async Task RetentionRefusesACutoffInTheDatabasesFuture()
    {
        var transaction = await BeginAsync();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            SqlServerOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                SqlServerBilling.Outbox,
                Route,
                DateTimeOffset.UtcNow.AddMinutes(5),
                10,
                Token
            )
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            SqlServerInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                SqlServerBilling.Inbox,
                Subscription,
                "orders",
                DateTimeOffset.UtcNow.AddMinutes(5),
                10,
                Token
            )
        );
        await transaction.RollbackAsync(Token);
    }

    // SET NOCOUNT ON, left on a pooled session or set by the server's user options, makes
    // ExecuteNonQuery report -1 rows. Every result decided on a changed-row count still holds.
    [Fact]
    public async Task EveryRowCountHoldsOnASessionWithNoCountOn()
    {
        var session = await OpenAsync();
        await using (var noCount = session.CreateCommand())
        {
            noCount.CommandText = "SET NOCOUNT ON";
            await noCount.ExecuteNonQueryAsync(Token);
        }

        await AssertInboxRowCountsAsync(session);
        await AssertOutboxRowCountsAsync(session);
    }

    // A trigger's statements add to ExecuteNonQuery's count unless the trigger sets NOCOUNT ON;
    // the inbox's results count the statement alone. The outbox refuses triggers (below).
    [Fact]
    public async Task InboxRowCountsLeaveOutATriggersStatements()
    {
        await DefineAsync("CREATE TABLE billing.inbox_audit (step int)");
        await DefineAsync(
            """
            CREATE TRIGGER billing.inbox_audit_trigger ON billing.inbox
            AFTER INSERT, UPDATE, DELETE AS
            BEGIN
                INSERT INTO billing.inbox_audit (step) VALUES (1);
                INSERT INTO billing.inbox_audit (step) VALUES (2);
            END
            """
        );

        await AssertInboxRowCountsAsync(await OpenAsync());
        Assert.NotEqual(0L, await CountAsync("billing.inbox_audit"));
    }

    // Documented limit: the claim returns the claimed row with OUTPUT, which SQL Server refuses
    // with error 334 on a table that has an enabled trigger.
    [Fact]
    public async Task ATriggerOnTheOutboxTableFailsTheClaim()
    {
        await DefineAsync(
            "CREATE TRIGGER billing.outbox_trigger ON billing.[outbox]]messages] AFTER UPDATE AS SET NOCOUNT ON"
        );
        await EnqueueAsync(Message());

        var error = await Assert.ThrowsAsync<SqlException>(async () =>
            await new SqlServerOutboxDispatcher<Billing>(
                SqlServerBilling.Outbox,
                new Publisher(),
                Dispatch
            ).DispatchNextAsync(await OpenAsync(), Token)
        );
        Assert.Equal(334, error.Number);
    }

    // Text parameters are declared nvarchar(4000), or nvarchar(max) past 4,000 characters, never
    // with the value's own length, so enqueues of different lengths share a cached plan.
    [Fact]
    public async Task EnqueuesOfDifferentLengthsShareOneCachedPlanUpTo4000Characters()
    {
        var table = new StorageTable("billing", "plans_" + Guid.NewGuid().ToString("N"));
        await DefineAsync(SqlServerMessagingSchema.CreateOutboxTableSql(table));
        var outbox = new SqlServerOutbox<Billing>(table);

        foreach (int length in new[] { 3, 39, 4000 })
            await EnqueueAsync(outbox, length);
        Assert.Equal(1, await CachedInsertPlansAsync(table));

        // The payload declares nvarchar(max) past 4,000 characters: one more plan, whatever the
        // length.
        foreach (int length in new[] { 4001, 9000 })
            await EnqueueAsync(outbox, length);
        Assert.Equal(2, await CachedInsertPlansAsync(table));
    }

    [Fact]
    public void IdentifiersLongerThanSqlServerHoldsAreRefusedBeforeAnyDatabaseWork()
    {
        var tooLong = new StorageTable("billing", new string('t', 129));
        Assert.Throws<ArgumentException>(() => new SqlServerOutbox<Billing>(tooLong));
        Assert.Throws<ArgumentException>(() => new SqlServerInbox<Billing>(tooLong));
        Assert.Throws<ArgumentException>(() =>
            SqlServerMessagingSchema.CreateOutboxTableSql(tooLong)
        );
        Assert.Contains(
            "CREATE TABLE [billing].[" + new string('t', 128) + "]",
            SqlServerMessagingSchema.CreateInboxTableSql(
                new StorageTable("billing", new string('t', 128))
            ),
            StringComparison.Ordinal
        );
    }

    // Retention keeps dispatched rows, so a backlog read that scanned them would cost the
    // retained history on every poll. The pending and dead-letter counts each read their filtered
    // index, which includes the filter columns: without them SQL Server cannot prove a row meets
    // the filter and scans the clustered index instead (12,298 against 226 logical reads in the
    // measurement in the PR).
    [Fact]
    public async Task BacklogReadUsesThePendingAndDeadLetterIndexesAndNoDispatchedRow()
    {
        var session = await OpenAsync();
        await using (var seed = session.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO billing."outbox]messages" (message_id, route_key, message_name, schema_version, payload, attempts, dispatched_at)
                SELECT NEWID(), N'billing.invoiced', N'billing.invoiced', 1, N'{}', 1, SYSDATETIMEOFFSET()
                FROM (SELECT TOP (20000) 1 AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
                INSERT INTO billing."outbox]messages" (message_id, route_key, message_name, schema_version, payload, attempts)
                SELECT NEWID(), CASE WHEN n % 2 = 0 THEN N'billing.invoiced' ELSE N'billing.other' END, N'billing.invoiced', 1, N'{}', 0
                FROM (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
                INSERT INTO billing."outbox]messages" (message_id, route_key, message_name, schema_version, payload, attempts,
                    failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
                SELECT NEWID(), N'billing.invoiced', N'billing.invoiced', 1, N'{}', 1, 1, 1, SYSDATETIMEOFFSET(), N'failed', SYSDATETIMEOFFSET()
                FROM (SELECT TOP (3) 1 AS n FROM sys.all_objects) AS rows;
                UPDATE STATISTICS billing."outbox]messages" WITH FULLSCAN;
                ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
                """;
            await seed.ExecuteNonQueryAsync(Token);
        }

        var backlog = await InTransactionAsync(await OpenAsync(), transaction =>
            SqlServerOutboxDiagnostics.ReadBacklogAsync(
                (SqlTransaction)transaction,
                SqlServerBilling.Outbox,
                Route,
                Token
            )
        );
        Assert.Equal(1000, backlog.Pending);
        Assert.Equal(3, backlog.DeadLetters);

        // The plan cache is instance-wide and every proof database runs the same statement text,
        // so read only the plan compiled in this proof's database, and exclude this query itself.
        await using var plan = session.CreateCommand();
        plan.CommandText = """
            SELECT CAST(compiled.query_plan AS nvarchar(max))
            FROM (
                SELECT DISTINCT stats.plan_handle
                FROM sys.dm_exec_query_stats AS stats
                CROSS APPLY sys.dm_exec_sql_text(stats.sql_handle) AS statement
                WHERE CHARINDEX(N'DECLARE @at datetimeoffset(7)', statement.text) > 0
                    AND CHARINDEX(N'dm_exec_query_stats', statement.text) = 0
            ) AS cached
            CROSS APPLY sys.dm_exec_query_plan(cached.plan_handle) AS compiled
            WHERE compiled.dbid = DB_ID()
            """;
        var plans = new List<string>();
        await using (var reader = await plan.ExecuteReaderAsync(Token))
        {
            while (await reader.ReadAsync(Token))
            {
                plans.Add(reader.GetString(0));
            }
        }
        string xml = Assert.Single(plans);
        string[] read = System
            .Text.RegularExpressions.Regex.Matches(xml, "<Object [^>]*Index=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value)
            .ToArray();
        Assert.Equal(["[ix_pending]", "[ix_dead_letters]"], read);
    }

    private async Task<SqlConnection> OpenAsync()
    {
        var session = new SqlConnection(connection);
        opened.Add(session);
        await session.OpenAsync(Token);
        return session;
    }

    private async Task DefineAsync(string ddl)
    {
        var session = await OpenAsync();
        await using var command = session.CreateCommand();
        command.CommandText = ddl;
        await command.ExecuteNonQueryAsync(Token);
    }

    // Every inbox result decided on a changed-row count, on one session: intake, failure
    // accounting, retry, completion and retention.
    private async Task AssertInboxRowCountsAsync(SqlConnection session)
    {
        var message = Incoming();
        var processor = new SqlServerInboxProcessor<Billing>(
            SqlServerBilling.Inbox,
            new(TimeSpan.Zero),
            new DeadLetterInboxFailure()
        );

        Assert.Equal(
            InboxReceiveResult.Queued,
            await InTransactionAsync(session, transaction =>
                Inbox.ReceiveAsync(transaction, Subscription, message, Token)
            )
        );
        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await InTransactionAsync(session, transaction =>
                processor.ProcessNextAsync(transaction, Subscription, new Handler(true), Token)
            )
        );

        var receipt = await ScalarAsync<Guid>(
            "SELECT receipt_id FROM billing.inbox WHERE message_id = @id",
            message.MessageId
        );
        long revision = await ScalarAsync<long>(
            "SELECT revision FROM billing.inbox WHERE message_id = @id",
            message.MessageId
        );
        Assert.Equal(
            InboxRetryResult.Retried,
            await InTransactionAsync(session, transaction =>
                new SqlServerInboxDeadLetters<Billing>(SqlServerBilling.Inbox).RetryAsync(
                    transaction,
                    Subscription,
                    message.ProducerKey,
                    message.MessageId,
                    receipt,
                    revision,
                    Token
                )
            )
        );
        Assert.Equal(
            InboxProcessingResult.Processed,
            await InTransactionAsync(session, transaction =>
                processor.ProcessNextAsync(transaction, Subscription, new Handler(false), Token)
            )
        );

        var cutoff = await CutoffAfterCompletedWorkAsync();
        Assert.Equal(
            1,
            await InTransactionAsync(session, transaction =>
                SqlServerInboxRetention.DeleteProcessedBatchAsync(
                    transaction,
                    SqlServerBilling.Inbox,
                    Subscription,
                    message.ProducerKey,
                    cutoff,
                    10,
                    Token
                )
            )
        );
    }

    // Every outbox result decided on a changed-row count, on one session: failure accounting,
    // retry, completion and retention.
    private async Task AssertOutboxRowCountsAsync(SqlConnection session)
    {
        var message = Message();
        await InTransactionAsync(session, async transaction =>
        {
            await Outbox.EnqueueAsync(transaction, message, Token);
            return true;
        });

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await new SqlServerOutboxDispatcher<Billing>(
                SqlServerBilling.Outbox,
                new Publisher { Failing = true },
                Dispatch,
                new FixedPolicy(new OutboxFailureDecision.DeadLetter("billing.refused"))
            ).DispatchNextAsync(session, Token)
        );

        long revision = await ScalarAsync<long>(
            "SELECT revision FROM billing.[outbox]]messages] WHERE message_id = @id",
            message.MessageId
        );
        Assert.Equal(
            OutboxRetryResult.Retried,
            await InTransactionAsync(session, transaction =>
                new SqlServerOutboxDeadLetters<Billing>(SqlServerBilling.Outbox).RetryAsync(
                    transaction,
                    Route,
                    message.MessageId,
                    revision,
                    Token
                )
            )
        );
        Assert.Equal(
            OutboxDispatchResult.Published,
            await new SqlServerOutboxDispatcher<Billing>(
                SqlServerBilling.Outbox,
                new Publisher(),
                Dispatch
            ).DispatchNextAsync(session, Token)
        );

        var cutoff = await CutoffAfterCompletedWorkAsync();
        Assert.Equal(
            1,
            await InTransactionAsync(session, transaction =>
                SqlServerOutboxRetention.DeleteCompletedBatchAsync(
                    transaction,
                    SqlServerBilling.Outbox,
                    Route,
                    cutoff,
                    10,
                    Token
                )
            )
        );
    }

    private static async Task<T> InTransactionAsync<T>(
        SqlConnection session,
        Func<DbTransaction, Task<T>> operation
    )
    {
        await using var transaction = await session.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        var result = await operation(transaction);
        await transaction.CommitAsync(Token);
        return result;
    }

    // A cutoff strictly after every completion so far: SYSDATETIMEOFFSET() advances in steps, so
    // a reading straight after a completion can equal its time.
    private async Task<DateTimeOffset> CutoffAfterCompletedWorkAsync()
    {
        const string now = "SELECT SYSDATETIMEOFFSET()";
        var completedBy = await ScalarAsync<DateTimeOffset>(now, null);
        DateTimeOffset cutoff;
        do cutoff = await ScalarAsync<DateTimeOffset>(now, null);
        while (cutoff <= completedBy);

        return cutoff;
    }

    // Enqueues a message whose payload text has the given length, with a route key and metadata
    // whose lengths vary too.
    private async Task EnqueueAsync(SqlServerOutbox<Billing> outbox, int payloadLength)
    {
        string suffix = new('x', payloadLength % 50);
        var message = new OutgoingMessage(
            Guid.NewGuid(),
            Route + suffix,
            Route + suffix,
            1,
            JsonSerializer.SerializeToElement(new string('a', payloadLength - 2)),
            "tenant" + suffix,
            "correlation" + suffix
        );
        Assert.Equal(payloadLength, message.Payload.GetRawText().Length);

        var transaction = await BeginAsync();
        await outbox.EnqueueAsync(transaction, message, Token);
        await transaction.CommitAsync(Token);
    }

    // The cached plans of the INSERT into this test's own table; each declaration of the
    // statement's parameters is a separate entry.
    private async Task<int> CachedInsertPlansAsync(StorageTable table)
    {
        var session = await OpenAsync();
        await using var command = session.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM sys.dm_exec_query_stats AS stats
            CROSS APPLY sys.dm_exec_sql_text(stats.sql_handle) AS statement
            WHERE CHARINDEX(@insert, statement.text) > 0
            """;
        command.Parameters.AddWithValue("insert", $"INSERT INTO [{table.Schema}].[{table.Name}]");
        return (int)(await command.ExecuteScalarAsync(Token))!;
    }

    private async Task<DbTransaction> BeginAsync() =>
        await (await OpenAsync()).BeginTransactionAsync(IsolationLevel.ReadCommitted, Token);

    private async Task EnqueueAsync(OutgoingMessage message)
    {
        var transaction = await BeginAsync();
        await Outbox.EnqueueAsync(transaction, message, Token);
        await transaction.CommitAsync(Token);
    }

    private async Task<InboxReceiveResult> ReceiveAsync(IncomingMessage message)
    {
        var transaction = await BeginAsync();
        var result = await Inbox.ReceiveAsync(transaction, Subscription, message, Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    // The pending index without the order the step reads in, so every plan sorts.
    private const string PendingIndexOutOfOrder = """
        CREATE INDEX [ix_pending] ON billing.inbox (subscription_key, available_at)
        INCLUDE (received_at, producer_key, message_id, processed_at, dead_lettered_at)
        WHERE processed_at IS NULL AND dead_lettered_at IS NULL WITH (DROP_EXISTING = ON)
        """;

    // One committed step in its own transaction.
    private async Task<InboxProcessingResult> ProcessAsync(Func<InboxDelivery, Task> handle) =>
        await InTransactionAsync(await OpenAsync(), transaction =>
            new SqlServerInboxProcessor<Billing>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero)
            ).ProcessNextAsync(transaction, Subscription, new HoldingHandler(handle), Token)
        );

    // One committed step whose handler fails and whose policy dead-letters the delivery.
    private async Task<InboxProcessingResult> FailAsync() =>
        await InTransactionAsync(await OpenAsync(), transaction =>
            new SqlServerInboxProcessor<Billing>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero),
                new DeadLetterInboxFailure()
            ).ProcessNextAsync(transaction, Subscription, new Handler(true), Token)
        );

    private Task MakeFirstAsync(IncomingMessage message) =>
        ExecuteAsync(
            "UPDATE billing.inbox SET available_at = DATEADD(hour, -1, available_at) WHERE message_id = @id",
            message.MessageId
        );

    // Two steps are open at once, the second inside the first one's handler, so it passes a delivery
    // that is held. Each must take the next delivery and lock only that one.
    private async Task AssertTwoOpenStepsAsync(Guid first, Guid second)
    {
        var handled = new List<Guid>();
        var held = new List<(int Rows, int Pages)>();
        async Task RecordAsync(InboxDelivery delivery)
        {
            handled.Add(delivery.Message.MessageId);
            held.Add(await HeldInboxLocksAsync(delivery.Transaction));
        }

        Assert.Equal(
            InboxProcessingResult.Processed,
            await ProcessAsync(async delivery =>
            {
                await RecordAsync(delivery);
                Assert.Equal(
                    InboxProcessingResult.Processed,
                    await ProcessAsync(RecordAsync).WaitAsync(TimeSpan.FromSeconds(10), Token)
                );
            })
        );
        Assert.Equal([first, second], handled);
        Assert.Equal([1, 1], held.Select(locks => locks.Rows));
        // The second step can keep an intent lock on the page of the delivery it passed.
        Assert.Equal(1, held[0].Pages);
        Assert.InRange(held[1].Pages, 1, 2);
    }

    // The locks a step's transaction holds in the inbox: its rows, plus any lock on the whole table
    // that is more than the intent to lock rows, and the pages it holds an intent lock on.
    private static async Task<(int Rows, int Pages)> HeldInboxLocksAsync(DbTransaction transaction)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(CASE WHEN locks.resource_type <> 'PAGE' THEN 1 END),
                COUNT(CASE WHEN locks.resource_type = 'PAGE' THEN 1 END)
            FROM sys.dm_tran_locks AS locks
            LEFT JOIN sys.partitions AS part ON part.hobt_id = locks.resource_associated_entity_id
            WHERE locks.request_session_id = @@SPID AND locks.request_status = 'GRANT'
                AND ((locks.resource_type IN ('KEY', 'PAGE') AND part.object_id = OBJECT_ID('billing.inbox'))
                    OR (locks.resource_type = 'OBJECT' AND locks.request_mode NOT IN ('IS', 'IX')
                        AND locks.resource_associated_entity_id = OBJECT_ID('billing.inbox')))
            """;
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private async Task WaitForBlockedSessionAsync()
    {
        var observer = await OpenAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            await using var command = observer.CreateCommand();
            command.CommandText =
                "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND blocking_session_id <> 0";
            if ((int)(await command.ExecuteScalarAsync(timeout.Token))! > 0)
                return;

            await Task.Delay(20, timeout.Token);
        }
    }

    // Waits on the database clock until the committed lease of the only outbox row has ended.
    private async Task WaitForExpiredLeaseAsync()
    {
        var observer = await OpenAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            await using var command = observer.CreateCommand();
            command.CommandText =
                "SELECT COUNT(*) FROM billing.[outbox]]messages] WHERE lease_until <= SYSDATETIMEOFFSET()";
            if ((int)(await command.ExecuteScalarAsync(timeout.Token))! > 0)
                return;

            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task ExecuteOnAsync(DbTransaction transaction, string sql)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    // Only fixed table names and predicates from this file are concatenated.
    private async Task<long> CountAsync(string table, string? where = null) =>
        await ScalarAsync<int>(
            "SELECT COUNT(*) FROM " + table + (where is null ? "" : " WHERE " + where),
            null
        );

    private async Task<T> ScalarAsync<T>(string sql, Guid? id)
    {
        var session = await OpenAsync();
        await using var command = session.CreateCommand();
        command.CommandText = sql;
        if (id is { } value)
            command.Parameters.AddWithValue("id", value);
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }

    private async Task ExecuteAsync(string sql, Guid id)
    {
        var session = await OpenAsync();
        await using var command = session.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("id", id);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
    }

    private static OutgoingMessage Message(string route = Route) =>
        new(Guid.NewGuid(), route, route, 1, JsonSerializer.SerializeToElement(new { amount = 7 }));

    private static IncomingMessage Incoming(
        string payload = """{"amount":7}""",
        Guid? id = null,
        string producer = "orders"
    ) =>
        new(
            id ?? Guid.NewGuid(),
            producer,
            "orders.placed",
            1,
            JsonElement.Parse(payload, default),
            "tenant-alpha"
        );

    private sealed class Publisher : IMessagePublisher
    {
        public List<OutgoingMessage> Published { get; } = [];
        public bool Failing { get; init; }

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            if (Failing)
                throw new InvalidOperationException("The broker refused the message.");
            Published.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedPolicy(OutboxFailureDecision decision) : IOutboxFailurePolicy<Billing>
    {
        public OutboxFailureDecision Decide(OutboxFailure failure) => decision;
    }

    private sealed class DeadLetterInboxFailure : IInboxFailurePolicy<Billing>
    {
        public InboxFailureDecision Decide(InboxFailure failure) =>
            new InboxFailureDecision.DeadLetter("billing.refused");
    }

    private sealed class Handler(bool failing) : IInboxHandler<Billing>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            failing
                ? Task.FromException(
                    new InvalidOperationException("The invoice could not be issued.")
                )
                : Task.CompletedTask;
    }

    private sealed class HoldingHandler(Func<InboxDelivery, Task> handle) : IInboxHandler<Billing>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            handle(delivery);
    }

    // Runs the test's hold, then returns or fails as a transport would.
    private sealed class HoldingPublisher(Func<Task> hold, bool failing) : IMessagePublisher
    {
        public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            await hold();
            if (failing)
                throw new InvalidOperationException("The broker refused the message.");
        }
    }

    // Writes, then fails with XACT_ABORT ON, which makes SQL Server roll back the whole
    // transaction for the error instead of only the statement.
    private sealed class AbortingHandler : IInboxHandler<Billing>
    {
        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            await using var command = delivery.Transaction.Connection!.CreateCommand();
            command.Transaction = delivery.Transaction;
            command.CommandText = """
                SET XACT_ABORT ON;
                INSERT INTO billing.invoices (id) VALUES ('00000000-0000-0000-0000-000000000001');
                INSERT INTO billing.invoices (id) VALUES ('00000000-0000-0000-0000-000000000001');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
