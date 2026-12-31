using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

public sealed class SqliteDueIntentBacklogTests : DueIntentBacklogBehaviour<BillingStore>
{
    // SQLite keeps 'now' for one step of a statement, and each row of a result is a step. This
    // connection's clock moves an hour at every reading, so a read that takes the time for each row, or
    // once to compare and once to report, reads it more than once.
    [Fact]
    public async Task BacklogReads_WithSeveralRows_ReadTheClockOnce()
    {
        await using var harness = await HarnessAsync();
        foreach (string scope in new[] { "billing", "orders", "returns" })
        {
            await StageAsync(harness, Occurrence(scope), Due);
            await StageAsync(harness, Occurrence(scope), Due.AddHours(1));
            await harness.CommitAsync(transaction =>
                harness.Storage.Inbox.ReceiveAsync(
                    transaction,
                    scope,
                    new(Guid.NewGuid(), "orders", "orders.placed", 1, Json("{}")),
                    Token
                )
            );
        }

        var connection = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        int readings = 0;
        connection.CreateFunction("julianday", (string _) =>
            Due.AddHours(readings++).ToUnixTimeMilliseconds() / 86_400_000.0 + 2440587.5
        );
        await using var transaction = connection.BeginTransaction(deferred: true);

        var intents = await harness.BacklogAsync(transaction);
        Assert.Equal(1, readings);
        Assert.Equal(Due, intents.ObservedAt);
        Assert.Equal(
            [new("billing", 2, 1, Due), new("orders", 2, 1, Due), new("returns", 2, 1, Due)],
            intents.Scopes
        );

        var inbox = await harness.Storage.InboxBacklogAsync(transaction);
        Assert.Equal(2, readings);
        Assert.Equal(Due.AddHours(1), inbox.ObservedAt);
        Assert.Equal(3, inbox.Subscriptions.Count);
    }

    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await SqliteScheduling.CreateAsync<BillingStore>();
}
