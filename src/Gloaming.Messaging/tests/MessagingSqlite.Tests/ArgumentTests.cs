using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

public sealed class ArgumentTests()
    : ArgumentBehaviour<ArgumentTests.Billing>(
        SqliteCaller.Unopened<Billing>(),
        new UntouchableTransaction()
    )
{
    public sealed class Billing;

    // That the registration and the store pass the limit on; the rule itself is StoreArgumentTests'.
    [Fact]
    public async Task ContributionSet_LargerThanItsStoreAccepts_IsRejectedBeforeUsingTheTransaction()
    {
        await using var provider = new ServiceCollection()
            .AddSqliteOutbox<Billing>(SqliteBilling.Outbox)
            .AddSqliteDueIntents<Billing>(SqliteScheduling.DueIntents, SqliteBilling.Outbox)
            .AddSqliteContributionSets<Billing>(
                SqliteScheduling.Sets,
                SqliteScheduling.Contributions,
                maximumExpected: 2
            )
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sets = scope.ServiceProvider.GetRequiredService<IContributionSets<Billing>>();

        await Assert.ThrowsAsync<ArgumentException>("definition", () =>
            sets.RegisterAsync(
                new UntouchableTransaction(),
                new("billing", Guid.NewGuid(), Guid.NewGuid()),
                new(["ana", "ben", "cyd"], 1, Message(), null),
                Token
            )
        );
    }
}
