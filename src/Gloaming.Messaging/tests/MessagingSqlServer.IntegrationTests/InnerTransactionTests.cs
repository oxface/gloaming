using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// A handler that sends BEGIN TRANSACTION as SQL text. SQL Server then only counts one transaction
// more, and a commit while the count is above one stores nothing.
public sealed class InnerTransactionTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    private const string PendingAndUncharged =
        "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0";

    // Whether the handler then returns or throws, no outcome of the step could be stored, so the step
    // reports none.
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task ProcessingStep_WhoseHandlerLeavesAnInnerTransactionOpen_NamesItsDeliveryAndChargesNone(
        int deliveries,
        bool throws
    )
    {
        for (int index = 0; index < deliveries; index++)
            await ReceiveAsync(Incoming());
        int position = deliveries / 2;
        List<Guid> called = [];
        var refused = new IOException("refused");
        var handler = new InvoiceHandler<Billing>(Harness)
        {
            AfterWrite = async (delivery, _) =>
            {
                called.Add(delivery.Message.MessageId);
                if (called.Count <= position)
                    return;

                await ExecuteAsync("BEGIN TRANSACTION", delivery.Transaction);
                if (throws)
                    throw refused;
            },
        };

        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            ProcessAsync(handler)
        );

        Assert.Equal(position + 1, called.Count);
        Assert.Equal(called[position], failure.MessageId);
        if (throws)
            Assert.Same(refused, failure.ProcessingFailure);
        else
            Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        Assert.IsType<InvalidOperationException>(failure.AccountingFailure);
        Assert.Equal(deliveries, await CountAsync("billing.inbox", PendingAndUncharged));
        Assert.Equal(0, await CountAsync("billing.invoices"));
    }

    // The handler's own step on the same processor and transaction starts with the raised count, which
    // must not become the count that the outer step compares with.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessingStep_WhoseHandlerRunsAnotherStepInItsOpenInnerTransaction_ChargesNone(
        bool throws
    )
    {
        var message = Incoming();
        await ReceiveAsync(message);
        var processor = Harness.Processor();
        var refused = new IOException("refused");
        var handler = new InvoiceHandler<Billing>(Harness)
        {
            AfterWrite = async (delivery, token) =>
            {
                await ExecuteAsync("BEGIN TRANSACTION", delivery.Transaction);
                Assert.Equal(
                    new InboxProcessingResult(0, 0),
                    await processor.ProcessAsync(
                        delivery.Transaction,
                        "another-subscription",
                        new RecordingHandler<Billing>(),
                        batchSize: 1,
                        token
                    )
                );
                if (throws)
                    throw refused;
            },
        };

        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            ProcessAsync(handler, processor: processor)
        );

        Assert.Equal(message.MessageId, failure.MessageId);
        if (throws)
            Assert.Same(refused, failure.ProcessingFailure);
        else
            Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        Assert.Equal(1, await CountAsync("billing.inbox", PendingAndUncharged));
        Assert.Equal(0, await CountAsync("billing.invoices"));
    }

    // The step compares the count with the one it started with, so a caller may have raised it too.
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task ProcessingStep_WhoseHandlersCommitTheirInnerTransaction_StoresEveryOutcome(
        int deliveries,
        bool insideAnInnerTransaction
    )
    {
        for (int index = 0; index < deliveries; index++)
            await ReceiveAsync(Incoming());
        var handler = new InvoiceHandler<Billing>(Harness)
        {
            AfterWrite = async (delivery, _) =>
            {
                await ExecuteAsync("BEGIN TRANSACTION", delivery.Transaction);
                await ExecuteAsync("COMMIT", delivery.Transaction);
            },
        };

        Assert.Equal(
            new InboxProcessingResult(deliveries, 0),
            await ProcessAsync(handler, insideAnInnerTransaction)
        );

        Assert.Equal(deliveries, await CountAsync("billing.inbox", "processed_at IS NOT NULL"));
        Assert.Equal(deliveries, await CountAsync("billing.invoices"));
    }

    // The failure of a handler that committed its inner transaction is recorded as any other.
    [Fact]
    public async Task ProcessingStep_WhoseHandlerFailsAfterItsInnerTransaction_RecordsTheFailure()
    {
        await ReceiveAsync(Incoming());
        var handler = new InvoiceHandler<Billing>(Harness)
        {
            Failing = true,
            AfterWrite = async (delivery, _) =>
            {
                await ExecuteAsync("BEGIN TRANSACTION", delivery.Transaction);
                await ExecuteAsync("COMMIT", delivery.Transaction);
            },
        };

        Assert.Equal(new InboxProcessingResult(0, 1), await ProcessAsync(handler));

        Assert.Equal(1, await CountAsync("billing.inbox", "failure_count = 1"));
        Assert.Equal(0, await CountAsync("billing.invoices"));
    }

    // One step on a connection of its own, which commits when the step returns and then closes.
    private async Task<InboxProcessingResult> ProcessAsync(
        IInboxHandler<Billing> handler,
        bool insideAnInnerTransaction = false,
        IInboxProcessor<Billing>? processor = null
    )
    {
        await using var session = await Harness.OpenAsync();
        await using DbTransaction transaction = await session.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        if (insideAnInnerTransaction)
            await ExecuteAsync("BEGIN TRANSACTION", transaction);
        var result = await (processor ?? Harness.Processor()).ProcessAsync(
            transaction,
            Subscription,
            handler,
            batchSize: 10,
            Token
        );
        if (insideAnInnerTransaction)
            await ExecuteAsync("COMMIT", transaction);
        await transaction.CommitAsync(Token);
        return result;
    }
}
