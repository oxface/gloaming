using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.Sqlite.Tests;

// The shared transaction cases through plain Microsoft.Data.Sqlite, and what this driver does with a
// transaction that ended.
public sealed class SqliteTransactionTests : TransactionBehaviour<BillingStore>
{
    // Microsoft.Data.Sqlite does not learn of a COMMIT sent as SQL text, so the completion commits
    // on its own before the step finds its savepoint gone: the delivery does not stay pending.
    [Fact]
    public async Task ProcessingStep_HandlerCommitsWithSqlText_FailsWithTheDeliveryProcessed()
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        var handler = new InvoiceHandler<BillingStore>(harness)
        {
            AfterWrite = (delivery, token) => ExecuteAsync(delivery.Transaction, "COMMIT", token),
        };

        await using (var transaction = await harness.BeginAsync())
        {
            await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor()
                    .ProcessNextAsync(transaction.Transaction, Subscription, handler, Token)
            );

            // The driver still holds the committed transaction and throws when it cannot roll it
            // back on disposal, so give it one to end.
            await ExecuteAsync(transaction.Transaction, "BEGIN", Token);
        }

        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "processed_at IS NOT NULL AND failure_count = 0"
            )
        );
    }

    // The driver clears the connection of a committed transaction, so the operation refuses it by
    // name. Npgsql keeps that connection and refuses the transaction itself.
    [Fact]
    public async Task StorageOperations_AfterTheirTransactionEnded_AreRefusedByName()
    {
        await using var harness = await HarnessAsync();
        await using var ended = await harness.BeginAsync();
        await ended.CommitAsync();

        await AssertRefusedByNameAsync(harness, ended.Transaction);
    }

    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();

    private static async Task ExecuteAsync(
        DbTransaction transaction,
        string sql,
        CancellationToken token
    )
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
    }
}
