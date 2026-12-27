using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// Without WAL, so that a reader waits for a writer too.
public sealed class SqliteCancellationTests : CancellationBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync()
    {
        var harness = await SqliteCaller.CreateAsync<BillingStore>();
        await using var journal = harness.Reads.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode = DELETE";
        Assert.Equal("delete", await journal.ExecuteScalarAsync(Token));
        return harness;
    }

    protected override async Task<IAsyncDisposable> HoldTableAsync(
        StorageHarness<BillingStore> harness,
        DbConnection waiter,
        string table
    ) => await SqliteLockWait.HoldDatabaseAsync((SqliteConnection)waiter, Token);

    protected override Task CancelOnceItWaitsAsync(
        StorageHarness<BillingStore> harness,
        DbConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    ) => SqliteLockWait.CancelOnceItWaitsAsync((SqliteConnection)waiter, operation, caller);
}
