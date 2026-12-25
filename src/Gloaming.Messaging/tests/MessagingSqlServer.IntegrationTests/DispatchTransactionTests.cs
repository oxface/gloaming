using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// SqlClient refuses only a transaction begun through its API, and nests its own inside every other
// one. The shared suite holds a transaction begun as text before the dispatch.
public sealed class DispatchTransactionTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    // The setting opens a transaction with the first statement that reads or writes a table. The
    // dispatcher's own check must not be that statement.
    [Fact]
    public async Task Dispatch_UnderImplicitTransactions_IsRejectedOnlyWhileOneIsOpen()
    {
        await EnqueueAsync(Message());
        var publisher = new RecordingPublisher();
        var connection = await Harness.OpenAsync();
        await RunAsync(connection, "SET IMPLICIT_TRANSACTIONS ON");
        await RunAsync(connection, "INSERT INTO billing.invoices (id) VALUES (NEWID())");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Harness.Dispatcher(publisher).DispatchNextAsync(connection, Token)
        );

        await RunAsync(connection, "COMMIT");
        Assert.Equal(1, await CountAsync("billing.invoices"));
        Assert.Empty(publisher.Messages);
        Assert.Equal(1, await CountAsync(Harness.OutboxTable, "attempts = 0"));

        Assert.Equal(
            OutboxDispatchResult.Published,
            await Harness.Dispatcher(publisher).DispatchNextAsync(connection, Token)
        );
        Assert.Equal(1, await CountAsync(Harness.OutboxTable, "dispatched_at IS NOT NULL"));
    }

    // A publisher that shares the dispatch connection. Inside its transaction the outcome would be
    // reported and could still roll back.
    [Theory]
    [InlineData(false, typeof(OutboxCompletionException))]
    [InlineData(true, typeof(OutboxFailureAccountingException))]
    public async Task Dispatch_WhosePublisherLeftATransactionOpen_ThrowsWithoutRecordingTheOutcome(
        bool fails,
        Type expected
    )
    {
        await EnqueueAsync(Message());
        var connection = await Harness.OpenAsync();
        var publisher = new RecordingPublisher
        {
            Failing = fails,
            OnPublish = async (_, _) =>
            {
                await RunAsync(connection, "BEGIN TRANSACTION");
                await RunAsync(connection, "INSERT INTO billing.invoices (id) VALUES (NEWID())");
            },
        };

        var failure = await Assert.ThrowsAsync(expected, () =>
            Harness.Dispatcher(publisher).DispatchNextAsync(connection, Token)
        );

        Assert.IsType<InvalidOperationException>(
            failure is OutboxFailureAccountingException accounting
                ? accounting.AccountingFailure
                : failure.InnerException
        );
        await RunAsync(connection, "COMMIT");
        Assert.Equal(1, await CountAsync("billing.invoices"));
        Assert.Equal(
            1,
            await CountAsync(
                Harness.OutboxTable,
                "lease_token IS NOT NULL AND dispatched_at IS NULL AND failure_count = 0"
            )
        );
    }

    private static async Task RunAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }
}
