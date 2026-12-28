using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// A trigger of the consumer's that returns a result set sends it to the client before whatever the
// command selects after its statement. No result that the store decides on a changed-row count
// comes from there.
public sealed class TriggerResultTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    // An AFTER trigger also runs for a statement that changed no row.
    [Fact]
    public async Task Intake_BesideATriggerThatReturnsARow_ReportsTheStoredDelivery()
    {
        await CreateReturningTriggerAsync("billing.inbox", "INSERT", 1);
        var message = Incoming();

        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(message));
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(message));
        Assert.Equal(1, await CountAsync("billing.inbox"));
    }

    [Fact]
    public async Task Completion_BesideATriggerThatReturnsARow_ReportsTheDeliveryProcessed()
    {
        await ReceiveAsync(Incoming());
        await CreateReturningTriggerAsync("billing.inbox", "UPDATE", 0);

        Assert.Equal(
            InboxProcessingResult.Processed,
            await ProcessAsync(new RecordingHandler<Billing>())
        );
        Assert.Equal(1, await CountAsync("billing.inbox", "processed_at IS NOT NULL"));
    }

    [Fact]
    public async Task FailureRecord_BesideATriggerThatReturnsARow_IsReportedAsRecorded()
    {
        await ReceiveAsync(Incoming());
        await CreateReturningTriggerAsync("billing.inbox", "UPDATE", 0);

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await ProcessAsync(new RecordingHandler<Billing> { Failing = true })
        );
        Assert.Equal(1, await CountAsync("billing.inbox", "failure_count = 1"));
    }

    [Fact]
    public async Task Redrive_OfAStaleRevisionBesideATriggerThatReturnsARow_IsNotApplied()
    {
        var message = Incoming();
        await ReceiveAsync(message);
        await ProcessAsync(
            new RecordingHandler<Billing> { Failing = true },
            new InboxPolicy<Billing>("billing.refused")
        );
        var receipt = await ScalarAsync<Guid>(
            "SELECT receipt_id FROM billing.inbox WHERE message_id = @id",
            message.MessageId
        );
        long revision = await ScalarAsync<long>(
            "SELECT revision FROM billing.inbox WHERE message_id = @id",
            message.MessageId
        );
        await CreateReturningTriggerAsync("billing.inbox", "UPDATE", 1);

        await using var transaction = await Harness.BeginAsync();
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await Harness.InboxDeadLetters.RedriveAsync(
                transaction.Transaction,
                Subscription,
                message.ProducerKey,
                message.MessageId,
                receipt,
                revision + 1,
                Token
            )
        );
    }

    [Fact]
    public async Task Retention_BesideATriggerThatReturnsARow_ReturnsTheDeletedCount()
    {
        var message = Incoming();
        await ReceiveAsync(message);
        await ProcessAsync(new RecordingHandler<Billing>());
        var cutoff = await Harness.CutoffAfterCompletedWorkAsync();
        await CreateReturningTriggerAsync("billing.inbox", "DELETE", 7);

        await using var transaction = await Harness.BeginAsync();
        Assert.Equal(
            1,
            await Harness.DeleteProcessedAsync(
                transaction.Transaction,
                Subscription,
                message.ProducerKey,
                cutoff
            )
        );
    }

    // The claim takes its row from UPDATE … OUTPUT, which SQL Server refuses beside an UPDATE
    // trigger. Triggers on the other statements run, and their rows stand in front of nothing.
    [Fact]
    public async Task Outbox_BesideInsertAndDeleteTriggersThatReturnRows_ReportsItsOwnResults()
    {
        await CreateReturningTriggerAsync("billing.[outbox]]messages]", "INSERT", 7);
        await CreateReturningTriggerAsync("billing.[outbox]]messages]", "DELETE", 7);
        var message = Message();
        await EnqueueAsync(message);
        var publisher = new RecordingPublisher();

        Assert.Equal(
            OutboxDispatchResult.Published,
            await Harness.Dispatcher(publisher).DispatchNextAsync(await Harness.OpenAsync(), Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);
        var cutoff = await Harness.CutoffAfterCompletedWorkAsync();
        await using var transaction = await Harness.BeginAsync();
        Assert.Equal(1, await Harness.DeleteCompletedAsync(transaction.Transaction, Route, cutoff));
    }

    // One processing step in a transaction that commits.
    private async Task<InboxProcessingResult> ProcessAsync(
        IInboxHandler<Billing> handler,
        IInboxFailurePolicy<Billing>? policy = null
    )
    {
        await using var transaction = await Harness.BeginAsync();
        var result = await Harness
            .Processor(policy)
            .ProcessNextAsync(transaction.Transaction, Subscription, handler, Token);
        await transaction.CommitAsync();
        return result;
    }

    // Only fixed names and values are concatenated.
    private Task CreateReturningTriggerAsync(string table, string statement, int value) =>
        ExecuteAsync(
            $"""
            CREATE TRIGGER billing.returns_on_{statement}
            ON {table}
            AFTER {statement}
            AS BEGIN SET NOCOUNT ON; SELECT {value}; END
            """
        );
}
