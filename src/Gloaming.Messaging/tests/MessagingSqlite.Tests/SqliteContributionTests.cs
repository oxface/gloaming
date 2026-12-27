using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

public sealed class SqliteContributionTests : ContributionBehaviour<BillingStore>
{
    // The foreign key between the tables resolves inside one database, which is a schema here.
    [Fact]
    public void ContributionTables_InTwoAttachedDatabases_AreRejectedBeforeConnecting()
    {
        var sets = new StorageTable("main", "sets");
        var contributions = new StorageTable("other", "contributions");
        var services = new ServiceCollection();
        foreach (
            var call in new Action[]
            {
                () => SqliteMessagingSchema.CreateContributionTablesSql(sets, contributions),
                () => services.AddSqliteContributionSets<BillingStore>(sets, contributions),
            }
        )
            Assert.Equal("contributions", Assert.Throws<ArgumentException>(call).ParamName);

        Assert.Empty(services);
    }

    protected override Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        SqliteScheduling.CreateAsync<BillingStore>();
}
