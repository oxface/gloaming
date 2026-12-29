using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// What an SQL error in one handler of an inbox step does to the others. PostgreSQL refuses every
// statement after an error until a rollback to a savepoint, which here belongs to one delivery.
public sealed class InboxTransactionTests(PostgreSqlFixture postgres) : StorageSuite<BillingStore>
{
    // The second handler hides its error and returns as if it had worked. Its completion is
    // refused, which is recorded as its failure.
    [Fact]
    public async Task ProcessingStep_WhoseHandlerHidesAnSqlError_RecordsThatFailureAndKeepsTheOthers()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        var queue = await ReceiveInOrderAsync(harness, 3);
        var handler = new InvoiceHandler<BillingStore>(harness)
        {
            AfterWrite = async (delivery, _) =>
            {
                if (delivery.Message.MessageId == queue[1])
                    await Assert.ThrowsAsync<PostgresException>(() =>
                        InsertAsync(delivery.Transaction, queue[1])
                    );
            },
        };

        await AssertTheSecondFailsAloneAsync(harness, handler);
    }

    // Another transaction holds the second invoice and waits for the first, which the batch holds.
    // The batch is the victim, because its session looks for a deadlock first. Its second delivery
    // loses the savepoint's work and with it the wait; the first invoice stays.
    [Fact]
    public async Task ProcessingStep_WhoseHandlerIsADeadlockVictim_RecordsThatFailureAndKeepsTheOthers()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        var queue = await ReceiveInOrderAsync(harness, 3);
        await using var other = await harness.BeginAsync();
        await InsertAsync(other.Transaction, queue[1]);
        Task? waiting = null;
        var handler = new InvoiceHandler<BillingStore>(harness)
        {
            AfterWrite = async (delivery, _) =>
            {
                if (delivery.Message.MessageId != queue[0])
                    return;

                await using var command = (
                    (NpgsqlConnection)delivery.Transaction.Connection!
                ).CreateCommand();
                command.CommandText = "SET LOCAL deadlock_timeout = '10ms'";
                await command.ExecuteNonQueryAsync(Token);
                waiting = InsertAsync(other.Transaction, queue[0], deadlockTimeout: "1min");
                await harness.WaitForBlockedSessionAsync();
            },
        };

        PostgresException? duplicate;
        try
        {
            await AssertTheSecondFailsAloneAsync(harness, handler);
        }
        finally
        {
            // The end of the batch ends the wait, and its session can't be closed before that.
            duplicate =
                await Record.ExceptionAsync(() =>
                    (waiting ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10), Token)
                ) as PostgresException;
        }

        // The batch committed the first invoice.
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate?.SqlState);
    }

    private static async Task AssertTheSecondFailsAloneAsync(
        NpgsqlHarness<BillingStore> harness,
        InvoiceHandler<BillingStore> handler
    )
    {
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(2, 1),
                await harness
                    .Processor()
                    .ProcessAsync(transaction.Transaction, Subscription, handler, 10, Token)
                    .WaitAsync(TimeSpan.FromSeconds(30), Token)
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(2L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(2L, await CountAsync(harness, harness.InboxTable, "processed_at IS NOT NULL"));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, "failure_count = 1"));
    }

    private static async Task InsertAsync(
        DbTransaction transaction,
        Guid id,
        string? deadlockTimeout = null
    )
    {
        await using var command = ((NpgsqlConnection)transaction.Connection!).CreateCommand();
        if (deadlockTimeout is not null)
        {
            command.CommandText = $"SET LOCAL deadlock_timeout = '{deadlockTimeout}'";
            await command.ExecuteNonQueryAsync(Token);
        }

        command.CommandText = "INSERT INTO billing.invoices (id) VALUES (@id)";
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(Token);
    }
}
