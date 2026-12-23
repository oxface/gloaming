using Gloaming.Samples.PersistenceDemo;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Persistence.Postgres.IntegrationTests;

// The persistence sample's own Program, run as its own process against a disposable database.
public sealed class SampleProgramTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task SampleProgram_OnAFreshDatabase_PrintsEachTenantsRowsAndRefusesAForeignRow()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var environment = new Dictionary<string, string>
        {
            ["PERSISTENCE_DEMO_CONNECTION_STRING"] = await postgres.CreateDatabaseAsync(
                deadline.Token
            ),
        };

        await using var demo = new ChildHost(typeof(DemoComposition).Assembly, environment);
        int exit = await demo.WaitForExitAsync(deadline.Token);

        Assert.True(exit == 0, demo.Output);
        string[] expected =
        [
            "demo-alpha: WIDGET availability=42",
            "demo-alpha: BUYER customer=Alpha Retail",
            "demo-beta: WIDGET availability=7",
            "demo-beta: BUYER customer=Beta Retail",
            "demo-alpha: sees demo-beta stock=False",
            "demo-alpha: refused a demo-beta row: ForeignOwner",
        ];
        Assert.Equal(expected, demo.StandardOutput.Split(Environment.NewLine)[..^1]);
    }
}
