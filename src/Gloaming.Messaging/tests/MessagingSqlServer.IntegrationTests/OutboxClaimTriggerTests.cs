using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// A claim beside an UPDATE trigger of the consumer's on the outbox table. The trigger runs inside
// the claim's UPDATE, before the claim reads its row back by its token.
public sealed class OutboxClaimTriggerTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    private const string Table = "billing.[outbox]]messages]";
    private const string OwnRow =
        $"FROM {Table} AS stored JOIN inserted ON inserted.message_id = stored.message_id";

    // What an INSTEAD OF trigger does in place of a claim or a completion.
    private const string MakeTheUpdate = $"""
        UPDATE stored
        SET lease_token = inserted.lease_token, lease_until = inserted.lease_until,
            attempts = inserted.attempts, revision = inserted.revision,
            dispatched_at = inserted.dispatched_at
        {OwnRow}
        """;

    // Rows with the types and the order of a whole message, after the first column's name.
    private const string ForgedMessage = """
        N'billing.forged' AS route_key, N'billing.forged' AS message_name, 1 AS schema_version,
        N'666' AS payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state,
        failure_count, failures_since_redrive
        FROM inserted
        """;

    private readonly RecordingPublisher _publisher = new();

    // The trigger's row has the types and the order of a whole message, so a read that took the
    // first result set, or any set by its shape, would publish it.
    [Fact]
    public async Task Claim_BesideATriggerThatReturnsAMessage_PublishesItsOwn()
    {
        var message = Message();
        await EnqueueAsync(message);
        await CreateTriggerAsync("AFTER", $"SELECT NEWID() AS message_id, {ForgedMessage}");

        Assert.Equal(OutboxDispatchResult.Published, await DispatchAsync());
        var published = Assert.Single(_publisher.Messages);
        Assert.Equal(message.MessageId, published.MessageId);
        Assert.Equal(7, published.Payload.GetProperty("amount").GetInt32());
        Assert.Equal(1, await CountAsync(Table, "dispatched_at IS NOT NULL"));
    }

    // The trigger leaves @@ERROR set after the claim's UPDATE, and no error reaches the caller.
    [Fact]
    public async Task Claim_BesideATriggerThatOnlySetsTheErrorNumber_PublishesItsOwn()
    {
        var message = Message();
        await EnqueueAsync(message);
        await CreateTriggerAsync("AFTER", "RAISERROR('noted', 10, 1) WITH SETERROR");

        Assert.Equal(OutboxDispatchResult.Published, await DispatchAsync());
        Assert.Equal(message.MessageId, Assert.Single(_publisher.Messages).MessageId);
        Assert.Equal(1, await CountAsync(Table, "dispatched_at IS NOT NULL"));
    }

    [Fact]
    public async Task Claim_BesideATriggerThatUpdatesAnotherMessage_PublishesItsOwn()
    {
        var message = Message();
        await EnqueueAsync(message);
        await EnqueueAsync(Message());
        await Harness.SetAsync(
            Harness.OutboxTable,
            message.MessageId,
            "available_at = DATEADD(hour, -1, available_at)"
        );
        await CreateTriggerAsync(
            "AFTER",
            $"UPDATE {Table} SET correlation_id = N'touched' WHERE message_id NOT IN (SELECT message_id FROM inserted)"
        );

        Assert.Equal(OutboxDispatchResult.Published, await DispatchAsync());
        Assert.Equal(message.MessageId, Assert.Single(_publisher.Messages).MessageId);
        Assert.Equal(
            1,
            await CountAsync(
                Table,
                "correlation_id = N'touched' AND attempts = 0 AND lease_token IS NULL"
            )
        );
    }

    [Fact]
    public async Task Claim_WithAnInsteadOfTriggerThatMakesTheUpdate_IsPublishedAndCompleted()
    {
        var message = Message();
        await EnqueueAsync(message);
        await CreateTriggerAsync("INSTEAD OF", MakeTheUpdate);

        Assert.Equal(OutboxDispatchResult.Published, await DispatchAsync());
        Assert.Equal(message.MessageId, Assert.Single(_publisher.Messages).MessageId);
        Assert.Equal(1, await CountAsync(Table, "dispatched_at IS NOT NULL AND attempts = 1"));
    }

    // The UPDATE found a row, but no stored row carries the token of this claim.
    [Theory]
    [InlineData("INSTEAD OF", "RETURN", "lease_token IS NULL AND attempts = 0")]
    [InlineData(
        "AFTER",
        $"UPDATE stored SET lease_token = NEWID() {OwnRow}",
        "lease_token IS NOT NULL AND attempts = 1"
    )]
    public async Task Claim_WhoseLeaseATriggerTakesAway_PublishesNothingAndReportsNoWork(
        string timing,
        string body,
        string left
    )
    {
        await EnqueueAsync(Message());
        await CreateTriggerAsync(timing, body);

        Assert.Equal(OutboxDispatchResult.NoWork, await DispatchAsync());
        Assert.Empty(_publisher.Messages);
        Assert.Equal(1, await CountAsync(Table, "dispatched_at IS NULL AND " + left));
    }

    // Triggers that leave the change as it was written. One is silent, one returns rows shaped like
    // messages, one returns such rows and then text under the name by which a batch finds its own rows,
    // one sets the error number without an error, and one makes the change itself. The completion fires
    // each of them too.
    [Fact]
    public async Task Batch_BesideATriggerThatLeavesItsChange_PublishesAndCompletesItsOwnMessages()
    {
        (string Timing, string Body)[] triggers =
        [
            ("AFTER", "DECLARE @rows int; SELECT @rows = COUNT(*) FROM inserted"),
            ("AFTER", $"SELECT NEWID() AS message_id, {ForgedMessage}"),
            (
                "AFTER",
                $"SELECT NEWID() AS gloaming_message_id, {ForgedMessage}; SELECT N'forged' AS gloaming_message_id"
            ),
            ("AFTER", "RAISERROR('noted', 10, 1) WITH SETERROR"),
            ("INSTEAD OF", MakeTheUpdate),
        ];
        var session = await Harness.OpenAsync();
        foreach (var (timing, body) in triggers)
        {
            var messages = new[] { Message(), Message(), Message() };
            foreach (var message in messages)
                await EnqueueAsync(message);
            await CreateTriggerAsync(timing, body);
            var publisher = new RecordingPublisher();

            var result = await Harness.Dispatcher(publisher).DispatchBatchAsync(session, 10, Token);

            Assert.True(new OutboxBatchResult(3, 0, 0) == result, $"{body}: {result}");
            Assert.Equal(
                messages.Select(message => message.MessageId).Order(),
                publisher.Messages.Select(message => message.MessageId).Order()
            );
            Assert.All(publisher.Messages, message => Assert.Equal(Route, message.RouteKey));
            Assert.Equal(0, await CountAsync(Table, "dispatched_at IS NULL OR attempts <> 1"));
            await ExecuteAsync("DROP TRIGGER billing.outbox_trigger");
        }
    }

    // A batch leaves out such a message, and publishes the messages in front of it and behind it. It
    // stays as the trigger left it, without the batch's token. A batch of nothing else found no work.
    [Theory]
    [InlineData(
        "INSTEAD OF",
        $"{MakeTheUpdate} WHERE inserted.schema_version = 1",
        "lease_token IS NULL AND attempts = 0"
    )]
    [InlineData(
        "AFTER",
        $"UPDATE stored SET lease_token = NEWID() {OwnRow} WHERE inserted.schema_version = 2",
        "lease_token IS NOT NULL AND attempts = 1"
    )]
    public async Task BatchClaim_WhoseLeaseATriggerTakesAway_PublishesTheOtherMessages(
        string timing,
        string body,
        string left
    )
    {
        var first = Message();
        var taken = new OutgoingMessage(Guid.NewGuid(), Route, Route, 2, first.Payload);
        var later = Message();
        foreach (var message in new[] { first, taken, later })
            await EnqueueAsync(message);
        await Harness.SetAsync(
            Harness.OutboxTable,
            first.MessageId,
            "available_at = DATEADD(hour, -2, available_at)"
        );
        await Harness.SetAsync(
            Harness.OutboxTable,
            taken.MessageId,
            "available_at = DATEADD(hour, -1, available_at)"
        );
        await CreateTriggerAsync(timing, body);
        Guid token = default;
        var publisher = new RecordingPublisher
        {
            OnPublish = async (message, _) =>
            {
                // The messages are published at once, and the harness has one connection.
                if (message.MessageId == first.MessageId)
                    token = await ScalarAsync<Guid>(
                        $"SELECT lease_token FROM {Table} WHERE message_id = @id",
                        message.MessageId
                    );
            },
        };
        var dispatcher = Harness.Dispatcher(publisher);
        var session = await Harness.OpenAsync();

        Assert.Equal(
            new OutboxBatchResult(2, 0, 0),
            await dispatcher.DispatchBatchAsync(session, 10, Token)
        );

        Assert.Equal(
            new[] { first.MessageId, later.MessageId }.Order(),
            publisher.Messages.Select(message => message.MessageId).Order()
        );
        Assert.Equal(2, await CountAsync(Table, "dispatched_at IS NOT NULL AND attempts = 1"));
        Assert.Equal(1, await CountAsync(Table, "schema_version = 2 AND " + left));
        Assert.Equal(0, await CountAsync(Table, $"lease_token = '{token}'"));

        await ExecuteAsync(
            $"UPDATE {Table} SET lease_until = '2001-01-01' WHERE lease_until IS NOT NULL"
        );
        Assert.Equal(
            new OutboxBatchResult(0, 0, 0),
            await dispatcher.DispatchBatchAsync(session, 10, Token)
        );
        Assert.Equal(2, publisher.Messages.Count);
    }

    // Every lease ends while the trigger delays the claim. The batch reads its rows by their token
    // and not by their lease.
    [Fact]
    public async Task BatchClaim_BesideATriggerSlowerThanItsLease_TakesEachMessageOnce()
    {
        await EnqueueAsync(Message());
        await EnqueueAsync(Message());
        await CreateTriggerAsync("AFTER", "WAITFOR DELAY '00:00:00.020'");
        var dispatcher = Harness.Dispatcher(
            _publisher,
            options: new()
            {
                LeaseDuration = TimeSpan.FromMilliseconds(1),
                RetryDelay = TimeSpan.Zero,
            }
        );

        Assert.Equal(
            new OutboxBatchResult(2, 0, 0),
            await dispatcher.DispatchBatchAsync(await Harness.OpenAsync(), 10, Token)
        );
        Assert.Equal(2, _publisher.Messages.Count);
        Assert.Equal(2, await CountAsync(Table, "dispatched_at IS NOT NULL AND attempts = 1"));
    }

    // A result set in front of the error: a reader that stopped there would lose the error.
    [Theory]
    [InlineData("SELECT 1; RAISERROR('refused', 16, 1)", 50000)]
    // The transaction ended in the trigger.
    [InlineData("SELECT 1; ROLLBACK", 3609)]
    public async Task Claim_BesideATriggerThatFails_ThrowsItsErrorAndLeavesTheMessageFree(
        string body,
        int number
    )
    {
        await EnqueueAsync(Message());
        await CreateTriggerAsync("AFTER", body);

        foreach (var dispatch in new Func<Task>[] { DispatchAsync, DispatchBatchAsync })
        {
            var error = await Assert.ThrowsAsync<SqlException>(dispatch);

            Assert.Equal(number, error.Number);
            Assert.Empty(_publisher.Messages);
            Assert.Equal(1, await CountAsync(Table, "lease_token IS NULL AND attempts = 0"));
        }
    }

    // The trigger waits for a locked table, so the lease is written when the caller cancels.
    [Fact]
    public async Task Claim_CancelledAfterItsUpdate_LeavesNoLease()
    {
        await EnqueueAsync(Message());
        await ExecuteAsync("CREATE TABLE billing.gate (id int)");
        await CreateTriggerAsync(
            "AFTER",
            "DECLARE @rows int; SELECT @rows = COUNT(*) FROM billing.gate WITH (READCOMMITTEDLOCK)"
        );
        await AssertCancelledAsync(
            (dispatcher, session, caller) => dispatcher.DispatchNextAsync(session, caller)
        );
        await AssertCancelledAsync(
            (dispatcher, session, caller) => dispatcher.DispatchBatchAsync(session, 10, caller)
        );

        async Task AssertCancelledAsync(
            Func<IOutboxDispatcher<Billing>, SqlConnection, CancellationToken, Task> dispatch
        )
        {
            await using var gate = await Harness.BeginAsync();
            await ExecuteAsync("INSERT INTO billing.gate (id) VALUES (1)", gate.Transaction);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var session = await Harness.OpenAsync();

            var dispatched = dispatch(Harness.Dispatcher(_publisher), session, caller.Token);
            await Harness.WaitForBlockedSessionAsync(session.ServerProcessId);
            var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                CancelledWait.CancelAsync(dispatched, caller)
            );

            Assert.Equal(caller.Token, cancelled.CancellationToken);
            await gate.RollbackAsync();
            Assert.Empty(_publisher.Messages);
            Assert.Equal(1, await CountAsync(Table, "lease_token IS NULL AND attempts = 0"));
        }
    }

    private async Task<OutboxDispatchResult> DispatchAsync() =>
        await Harness.Dispatcher(_publisher).DispatchNextAsync(await Harness.OpenAsync(), Token);

    private async Task DispatchBatchAsync() =>
        await Harness
            .Dispatcher(_publisher)
            .DispatchBatchAsync(await Harness.OpenAsync(), 10, Token);

    // Only fixed text is concatenated.
    private Task CreateTriggerAsync(string timing, string body) =>
        ExecuteAsync(
            $"""
            CREATE TRIGGER billing.outbox_trigger
            ON {Table}
            {timing} UPDATE
            AS BEGIN SET NOCOUNT ON; {body}; END
            """
        );
}
