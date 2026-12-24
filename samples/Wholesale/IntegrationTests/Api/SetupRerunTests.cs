using Gloaming.Samples.Wholesale.Api;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Protects: finite setup can run again on the database it set up.
public sealed class SetupRerunTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The owner is no superuser, so the second run works under the policies the first one forced.
    [Fact]
    public async Task DemoSetup_RunAgain_ExitsWithZeroAndKeepsTheStoredRows()
    {
        var logins = await ApiHostLogins.CreateAsync(postgres);
        string name = "setup_owner_" + Guid.NewGuid().ToString("N");
        var owner = new NpgsqlConnectionStringBuilder(logins.Owner)
        {
            Username = name,
            Password = "disposable-setup-owner",
        };
        await Sql.ExecuteAsync(
            logins.Owner,
            $"""
            CREATE ROLE {name} LOGIN CREATEROLE PASSWORD 'disposable-setup-owner';
            ALTER DATABASE "{owner.Database}" OWNER TO {name};
            """,
            Token
        );
        var environment = SetupInputTests.DemoSetupEnvironment(
            logins with
            {
                Owner = owner.ConnectionString,
            },
            fault: null
        );

        await RunDemoSetupAsync(environment);
        await Sql.ExecuteAsync(
            logins.Owner,
            "UPDATE sales.customer_profiles SET display_name = 'Edited Customer' WHERE organization_key = 'wholesale-alpha'",
            Token
        );
        await RunDemoSetupAsync(environment);

        await using var database = new NpgsqlConnection(logins.Owner);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            """
            SELECT ARRAY[
                (SELECT count(*) FROM access.memberships),
                (SELECT count(*) FROM inventory.stock_availability),
                (SELECT count(*) FROM sales.customer_profiles),
                (SELECT count(*) FROM sales.draft_orders),
                (SELECT count(*) FROM sales.customer_order_allowances),
                (SELECT count(*) FROM sales.customer_profiles WHERE display_name = 'Edited Customer')]
            """,
            database
        );
        object? counts = await command.ExecuteScalarAsync(Token);
        Assert.Equal(new long[] { 3, 2, 2, 2, 2, 1 }, (long[])counts!);
    }

    private static async Task RunDemoSetupAsync(Dictionary<string, string> environment)
    {
        await using var process = new ChildHost(
            typeof(DemoComposition).Assembly,
            environment,
            "--initialize-demo"
        );
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        Assert.True(await process.WaitForExitAsync(timeout.Token) == 0, process.Output);
    }
}
