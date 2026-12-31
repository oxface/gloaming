using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// A processing step beside a reader of its transaction that still has a row to read. With
// MultipleActiveResultSets SQL Server then refuses each savepoint, rollback to one and commit with
// error 3981 and ends the transaction. Without it SqlClient refuses every command.
public sealed class OpenReaderTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    private const int RefusedBesideAnotherResultSet = 3981;

    [Fact]
    public async Task ProcessingStep_BesideTheCallersOpenReader_FailsAndEndsTheTransaction()
    {
        await ReceiveAsync(Incoming());
        await using var transaction = await BeginAsync(multipleActiveResultSets: true);
        await WriteInvoiceAsync(transaction);
        await using var open = await OpenReaderAsync(transaction);
        var handler = new ReaderHandler(Harness);

        var refused = await Assert.ThrowsAsync<SqlException>(() =>
            ProcessAsync(transaction, handler)
        );

        Assert.Equal(RefusedBesideAnotherResultSet, refused.Number);
        Assert.Null(transaction.Connection);
        Assert.Equal(0, handler.Calls);
        await AssertNothingStoredAsync(deliveries: 1);
    }

    [Fact]
    public async Task ProcessingStep_BesideTheCallersOpenReaderWithoutMars_FailsAndKeepsTheTransaction()
    {
        await ReceiveAsync(Incoming());
        await using var transaction = await BeginAsync(multipleActiveResultSets: false);
        await WriteInvoiceAsync(transaction);
        var handler = new ReaderHandler(Harness);

        await using (await OpenReaderAsync(transaction))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProcessAsync(transaction, handler)
            );
        }

        Assert.NotNull(transaction.Connection);
        Assert.Equal(0, handler.Calls);
        await transaction.CommitAsync(Token);
        Assert.Equal(1, await CountAsync("billing.invoices"));
        await AssertPendingAndUnchargedAsync(deliveries: 1);
    }

    [Fact]
    public async Task ProcessingStep_AfterTheCallerClosedItsReader_ProcessesTheDelivery()
    {
        await ReceiveAsync(Incoming());
        await using var transaction = await BeginAsync(multipleActiveResultSets: true);
        await WriteInvoiceAsync(transaction);
        await using (await OpenReaderAsync(transaction)) { }

        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await ProcessAsync(transaction, new InvoiceHandler<Billing>(Harness))
        );
        await transaction.CommitAsync(Token);

        Assert.Equal(1, await CountAsync("billing.inbox", "processed_at IS NOT NULL"));
        Assert.Equal(2, await CountAsync("billing.invoices"));
    }

    // Nothing after the handler needs a savepoint, so the step can't notice the reader.
    [Fact]
    public async Task ProcessingStep_WhoseOnlyHandlerReturnsWithAnOpenReader_ReportsWhatTheCommitRefuses()
    {
        await ReceiveAsync(Incoming());
        await using var transaction = await BeginAsync(multipleActiveResultSets: true);
        var handler = new ReaderHandler(Harness);

        Assert.Equal(new InboxProcessingResult(1, 0), await ProcessAsync(transaction, handler));
        var refused = await Assert.ThrowsAsync<SqlException>(() => transaction.CommitAsync(Token));

        Assert.Equal(RefusedBesideAnotherResultSet, refused.Number);
        Assert.Null(transaction.Connection);
        Assert.Equal(1, handler.Calls);
        await handler.CloseAsync();
        await AssertNothingStoredAsync(deliveries: 1);
    }

    // The savepoint of the second delivery is what fails.
    [Fact]
    public async Task ProcessingStep_WhoseFirstOfTwoHandlersReturnsWithAnOpenReader_FailsAndEndsTheTransaction()
    {
        await ReceiveAsync(Incoming());
        await ReceiveAsync(Incoming());
        await using var transaction = await BeginAsync(multipleActiveResultSets: true);
        var handler = new ReaderHandler(Harness);

        var refused = await Assert.ThrowsAsync<SqlException>(() =>
            ProcessAsync(transaction, handler, batchSize: 2)
        );

        Assert.Equal(RefusedBesideAnotherResultSet, refused.Number);
        Assert.Null(transaction.Connection);
        Assert.Equal(1, handler.Calls);
        await handler.CloseAsync();
        await AssertNothingStoredAsync(deliveries: 2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ProcessingStep_WhoseHandlerThrowsWithAnOpenReader_ChargesNoneAndEndsTheTransaction(
        int batchSize
    )
    {
        for (int index = 0; index < batchSize; index++)
            await ReceiveAsync(Incoming());
        await using var transaction = await BeginAsync(multipleActiveResultSets: true);
        var handler = new ReaderHandler(Harness) { Failure = new IOException("refused") };

        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            ProcessAsync(transaction, handler, batchSize)
        );

        Assert.Same(handler.Failure, failure.ProcessingFailure);
        Assert.Equal(
            RefusedBesideAnotherResultSet,
            Assert.IsType<SqlException>(failure.AccountingFailure).Number
        );
        Assert.Null(transaction.Connection);
        Assert.Equal(1, handler.Calls);
        await handler.CloseAsync();
        await AssertNothingStoredAsync(deliveries: batchSize);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task ProcessingStep_WhoseHandlerLeavesAReaderOpenWithoutMars_ChargesNoneAndCannotCommit(
        int batchSize,
        bool throws
    )
    {
        for (int index = 0; index < batchSize; index++)
            await ReceiveAsync(Incoming());
        await using var transaction = await BeginAsync(multipleActiveResultSets: false);
        var handler = new ReaderHandler(Harness)
        {
            Failure = throws ? new IOException("refused") : null,
        };

        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            ProcessAsync(transaction, handler, batchSize)
        );

        if (throws)
            Assert.Same(handler.Failure, failure.ProcessingFailure);
        else
            Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        Assert.IsType<InvalidOperationException>(failure.AccountingFailure);
        Assert.NotNull(transaction.Connection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.CommitAsync(Token));
        Assert.NotNull(transaction.Connection);
        Assert.Equal(1, handler.Calls);
        await handler.CloseAsync();
        await transaction.RollbackAsync(Token);
        await AssertNothingStoredAsync(deliveries: batchSize);
    }

    private async Task<SqlTransaction> BeginAsync(bool multipleActiveResultSets)
    {
        var session = await Harness.OpenAsync(multipleActiveResultSets);
        return (SqlTransaction)
            await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, Token);
    }

    private Task<InboxProcessingResult> ProcessAsync(
        DbTransaction transaction,
        IInboxHandler<Billing> handler,
        int batchSize = 1
    ) => Harness.Processor().ProcessAsync(transaction, Subscription, handler, batchSize, Token);

    private Task WriteInvoiceAsync(DbTransaction transaction) =>
        ExecuteAsync("INSERT INTO billing.invoices (id) VALUES (NEWID())", transaction);

    // Two rows, of which one is read.
    private static async Task<DbDataReader> OpenReaderAsync(DbTransaction transaction)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 UNION ALL SELECT 2";
        var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        return reader;
    }

    private async Task AssertNothingStoredAsync(int deliveries)
    {
        Assert.Equal(0, await CountAsync("billing.invoices"));
        await AssertPendingAndUnchargedAsync(deliveries);
    }

    private async Task AssertPendingAndUnchargedAsync(int deliveries) =>
        Assert.Equal(
            deliveries,
            await CountAsync(
                "billing.inbox",
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0"
            )
        );

    // Writes an invoice, leaves a reader open, and then throws Failure or returns.
    private sealed class ReaderHandler(SqlClientHarness<Billing> harness) : IInboxHandler<Billing>
    {
        private readonly IInboxHandler<Billing> _writer = harness.InvoiceHandler();
        private DbDataReader? _open;

        public int Calls { get; private set; }
        public Exception? Failure { get; init; }

        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            Calls++;
            await _writer.HandleAsync(delivery, cancellationToken);
            _open = await OpenReaderAsync(delivery.Transaction);
            if (Failure is not null)
                throw Failure;
        }

        // The reader has to stay open until the test has seen what it causes.
        public ValueTask CloseAsync() => _open!.DisposeAsync();
    }
}
