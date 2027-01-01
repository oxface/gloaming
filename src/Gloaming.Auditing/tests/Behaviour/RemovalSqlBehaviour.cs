using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Auditing.Behaviour;

// The statement that the package's README gives for each database. Keep the two alike.
public abstract class RemovalSqlBehaviour(TestDatabase provider, string sql)
{
    private static readonly DateTimeOffset Before = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Statement_RepeatedWhileABatchIsFull_DeletesOnlyEntriesBeforeTheCutoffOldestFirst()
    {
        string connection = await RemovalDatabase.CreateAsync(provider, Token);
        var last = Before.AddMicroseconds(-1);
        DateTimeOffset[] kept = [Before, Before.AddMicroseconds(1), Before.AddDays(1)];
        DateTimeOffset[] left = [last, .. kept];
        var older = Enumerable.Range(1, 1000).Select(x => Before.AddMinutes(-x));
        await RemovalDatabase.StoreAsync(provider, connection, left.Concat(older), Token);

        Assert.Equal(1000, await RemoveAsync());
        Assert.Equal(left, await RemovalDatabase.TimesAsync(provider, connection, Token));
        Assert.Equal(1, await RemoveAsync());
        Assert.Equal(0, await RemoveAsync());
        Assert.Equal(kept, await RemovalDatabase.TimesAsync(provider, connection, Token));

        Task<int> RemoveAsync() =>
            RemovalDatabase.RemoveAsync(provider, connection, sql, Before, Token);
    }
}
