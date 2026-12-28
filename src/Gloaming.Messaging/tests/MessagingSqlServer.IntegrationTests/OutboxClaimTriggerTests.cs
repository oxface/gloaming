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

    private readonly RecordingPublisher _publisher = new();

    // The trigger's row has the types and the order of a whole message, so a read that took the
    // first result set, or any set by its shape, would publish it.
    [Fact]
    public async Task Claim_BesideATriggerThatReturnsAMessage_PublishesItsOwn()
    {
        var message = Message();
        await EnqueueAsync(message);
        await CreateTriggerAsync(
            "AFTER",
            """
            SELECT NEWID() AS message_id, N'billing.forged' AS route_key, N'billing.forged' AS message_name,
                   1 AS schema_version, N'666' AS payload, tenant_key, correlation_id, causation_id,
                   trace_parent, trace_state, failure_count, failures_since_redrive
            FROM inserted
            """
        );

        Assert.Equal(OutboxDispatchResult.Published, await DispatchAsync());
        var published = Assert.Single(_publisher.Messages);
        Assert.Equal(message.MessageId, published.MessageId);
        Assert.Equal(7, published.Payload.GetProperty("amount").GetInt32());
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
        await CreateTriggerAsync(
            "INSTEAD OF",
            $"""
            UPDATE stored
            SET lease_token = inserted.lease_token, lease_until = inserted.lease_until,
                attempts = inserted.attempts, revision = inserted.revision,
                dispatched_at = inserted.dispatched_at
            {OwnRow}
            """
        );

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

    // A batch ends its claim at such a message, as a single dispatch finds no work there. The message
    // stays as the trigger left it, without the batch's token, and those behind it stay unclaimed.
    [Theory]
    [InlineData(
        "INSTEAD OF",
        $"""
        IF EXISTS (SELECT 1 FROM inserted WHERE schema_version = 2) RETURN;
        UPDATE stored
        SET lease_token = inserted.lease_token, lease_until = inserted.lease_until,
            attempts = inserted.attempts, revision = inserted.revision,
            dispatched_at = inserted.dispatched_at
        {OwnRow}
        """,
        "lease_token IS NULL AND attempts = 0",
        0
    )]
    [InlineData(
        "AFTER",
        $"UPDATE stored SET lease_token = NEWID() {OwnRow} WHERE inserted.schema_version = 2",
        "lease_token IS NOT NULL AND attempts = 1",
        1
    )]
    public async Task BatchClaim_WhoseLeaseATriggerTakesAway_EndsAtThatMessage(
        string timing,
        string body,
        string left,
        int claimedNext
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
                token = await ScalarAsync<Guid>(
                    $"SELECT lease_token FROM {Table} WHERE message_id = @id",
                    message.MessageId
                ),
        };
        var dispatcher = Harness.Dispatcher(publisher);
        var session = await Harness.OpenAsync();

        Assert.Equal(
            new OutboxBatchResult(1, 0, 0),
            await dispatcher.DispatchBatchAsync(session, 10, Token)
        );

        Assert.Equal(first.MessageId, Assert.Single(publisher.Messages).MessageId);
        Assert.Equal(1, await CountAsync(Table, "schema_version = 2 AND " + left));
        Assert.Equal(0, await CountAsync(Table, $"lease_token = '{token}'"));
        Assert.Equal(
            1,
            await CountAsync(
                Table,
                $"message_id = '{later.MessageId}' AND attempts = 0 AND lease_token IS NULL"
            )
        );
        Assert.Equal(
            new OutboxBatchResult(claimedNext, 0, 0),
            await dispatcher.DispatchBatchAsync(session, 10, Token)
        );
    }

    // The first lease ends while the trigger delays the claim of the second message.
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

        var error = await Assert.ThrowsAsync<SqlException>(DispatchAsync);

        Assert.Equal(number, error.Number);
        Assert.Empty(_publisher.Messages);
        Assert.Equal(1, await CountAsync(Table, "lease_token IS NULL AND attempts = 0"));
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
        await using var gate = await Harness.BeginAsync();
        await ExecuteAsync("INSERT INTO billing.gate (id) VALUES (1)", gate.Transaction);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var session = await Harness.OpenAsync();

        var dispatch = Harness.Dispatcher(_publisher).DispatchNextAsync(session, caller.Token);
        await Harness.WaitForBlockedSessionAsync(session.ServerProcessId);
        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(dispatch, caller)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        await gate.RollbackAsync();
        Assert.Empty(_publisher.Messages);
        Assert.Equal(1, await CountAsync(Table, "lease_token IS NULL AND attempts = 0"));
    }

    private async Task<OutboxDispatchResult> DispatchAsync() =>
        await Harness.Dispatcher(_publisher).DispatchNextAsync(await Harness.OpenAsync(), Token);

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
