using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// ArgumentBehaviour for the scheduling stores: what they refuse before they use the caller's
// transaction. Nobody opens the harness, and the transaction throws when a store uses it.
public abstract class SchedulingArgumentBehaviour<TStore>(
    SchedulingHarness<TStore> unopened,
    DbTransaction untouchable
)
{
    private const string Scope = "billing";

    // That the registration and the store pass the limit on; the rule itself is
    // StoreArgumentTests'.
    [Fact]
    public async Task ContributionSet_LargerThanItsStoreAccepts_IsRejectedBeforeUsingTheTransaction()
    {
        var services = new ServiceCollection()
            .AddSingleton(unopened.Storage.Outbox)
            .AddSingleton(unopened.DueIntents());
        unopened.RegisterContributionSets(
            services,
            new("billing", "sets"),
            new("billing", "contributions"),
            maxExpected: 2
        );
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sets = scope.ServiceProvider.GetRequiredService<IContributionSets<TStore>>();

        await Assert.ThrowsAsync<ArgumentException>("definition", () =>
            sets.RegisterAsync(
                untouchable,
                new(Scope, Guid.NewGuid(), Guid.NewGuid()),
                new(["ana", "ben", "cyd"], 1, Completion(), null),
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    public async Task ClosedIntentRetention_WithAnInvalidScopeOrBatchSize_IsRejectedBeforeUsingTheTransaction()
    {
        await Assert.ThrowsAsync<ArgumentException>("scopeKey", () => DeleteAsync(Scope + " ", 1));
        foreach (int size in new[] { 0, MessagingStorageRules.MaxRetentionBatchSize + 1 })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>("batchSize", () =>
                DeleteAsync(Scope, size)
            );

        Task<int> DeleteAsync(string scope, int batchSize) =>
            unopened.DeleteClosedAsync(untouchable, scope, DateTimeOffset.UnixEpoch, batchSize);
    }

    [Fact]
    public void ContributionTables_ThatAreOneTable_AreRejectedWithoutARegistration()
    {
        var table = new StorageTable("billing", "sets");
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>("contributions", () =>
            unopened.CreateContributionTablesSql(table, table)
        );
        Assert.Throws<ArgumentException>("contributions", () =>
            unopened.RegisterContributionSets(services, table, table)
        );

        Assert.Empty(services);
    }

    private static OutgoingMessage Completion() =>
        new(Guid.NewGuid(), "billing.route", "billing.reminder", 1, JsonElement.Parse("{}"));
}
