using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// A processing step beside an UPDATE trigger of the consumer's on the inbox table. The step locks its
// delivery with a SELECT, for which no trigger runs, and stores its outcome with an UPDATE. What it
// reports beside a trigger that returns rows is in TriggerResultTests.
public sealed class InboxTriggerTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    [Theory]
    [InlineData(false, InboxProcessingResult.Processed, "processed_at IS NOT NULL")]
    [InlineData(
        true,
        InboxProcessingResult.FailureRecorded,
        "failure_count = 1 AND processed_at IS NULL"
    )]
    public async Task ProcessingStep_WithAnInsteadOfTriggerThatMakesTheUpdate_StoresItsOutcome(
        bool failing,
        InboxProcessingResult expected,
        string stored
    )
    {
        await ReceiveAsync(Incoming());
        await CreateTriggerAsync(
            "INSTEAD OF",
            """
            UPDATE stored
            SET processed_at = inserted.processed_at, revision = inserted.revision,
                failure_count = inserted.failure_count,
                failures_since_redrive = inserted.failures_since_redrive,
                last_failed_at = inserted.last_failed_at,
                last_failure_code = inserted.last_failure_code,
                available_at = inserted.available_at
            FROM billing.inbox AS stored JOIN inserted ON inserted.receipt_id = stored.receipt_id
            """
        );

        Assert.Equal(
            expected,
            await ProcessAsync(new RecordingHandler<Billing> { Failing = failing })
        );
        Assert.Equal(1, await CountAsync("billing.inbox", "revision = 1 AND " + stored));
    }

    [Fact]
    public async Task ProcessingStep_BesideATriggerThatUpdatesAnotherDelivery_CompletesItsOwn()
    {
        var message = Incoming();
        await ReceiveAsync(message);
        await ReceiveAsync(Incoming());
        await Harness.SetAsync(
            Harness.InboxTable,
            message.MessageId,
            "available_at = DATEADD(hour, -1, available_at)"
        );
        await CreateTriggerAsync(
            "AFTER",
            """
            UPDATE billing.inbox SET correlation_id = N'touched'
            WHERE receipt_id NOT IN (SELECT receipt_id FROM inserted)
            """
        );
        var handler = new RecordingHandler<Billing>();

        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(handler));
        Assert.Equal(message.MessageId, Assert.Single(handler.Handled).MessageId);
        Assert.Equal(1, await CountAsync("billing.inbox", "processed_at IS NOT NULL"));
        Assert.Equal(
            1,
            await CountAsync(
                "billing.inbox",
                "processed_at IS NULL AND correlation_id = N'touched'"
            )
        );
    }

    [Fact]
    public async Task ProcessingStep_BesideATriggerThatFails_ThrowsItsErrorAndStaysUnprocessed()
    {
        await ReceiveAsync(Incoming());
        await CreateTriggerAsync("AFTER", "RAISERROR('refused', 16, 1)");

        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            ProcessAsync(new RecordingHandler<Billing>())
        );

        Assert.Equal(50000, Assert.IsType<SqlException>(failure.InnerException).Number);
        Assert.Equal(
            1,
            await CountAsync("billing.inbox", "processed_at IS NULL AND failure_count = 0")
        );
    }

    // One step in a transaction that commits, or rolls back when the step throws.
    private async Task<InboxProcessingResult> ProcessAsync(IInboxHandler<Billing> handler)
    {
        await using var transaction = await Harness.BeginAsync();
        var result = await Harness
            .Processor()
            .ProcessNextAsync(transaction.Transaction, Subscription, handler, Token);
        await transaction.CommitAsync();
        return result;
    }

    // Only fixed text is concatenated.
    private Task CreateTriggerAsync(string timing, string body) =>
        ExecuteAsync(
            $"""
            CREATE TRIGGER billing.inbox_trigger
            ON billing.inbox
            {timing} UPDATE
            AS BEGIN SET NOCOUNT ON; {body}; END
            """
        );
}
