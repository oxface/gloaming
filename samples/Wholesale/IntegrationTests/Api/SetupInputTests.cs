using System.Net.Http.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Protects: finite setup input and runtime credential checks.
public sealed class SetupInputTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Every runtime database is a listener, so each refusal shows that startup stopped before a
    // connection; the "none" row is the paired control that reaches it.
    [Theory]
    [InlineData("none")]
    [InlineData("ConnectionStrings__Setup")]
    [InlineData("ConnectionStrings__RabbitMq")]
    [InlineData("Parameters__postgres-password")]
    public async Task HttpHost_OnStartup_ConnectsOnlyWhenGivenNoCredentialBeyondItsOwn(string key)
    {
        using var database = new ConnectionListener();
        var environment = new Dictionary<string, string>
        {
            ["ConnectionStrings__Access"] = database.Postgres,
            ["ConnectionStrings__Sales"] = database.Postgres,
            ["ConnectionStrings__Inventory"] = database.Postgres,
            ["ConnectionStrings__Setup"] = "",
            ["Parameters__postgres-password"] = "",
            ["Oidc__Authority"] = "https://identity.test",
            ["Oidc__ClientId"] = "configured-demo",
        };
        if (key != "none")
            environment[key] = "deliberately-forbidden-provisioning-value";

        await using var process = new ChildHost(typeof(DemoComposition).Assembly, environment);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        if (key == "none")
        {
            await process.WaitWhileRunningAsync(database.WaitForConnectionAsync, timeout.Token);
            return;
        }

        Assert.NotEqual(0, await process.WaitForExitAsync(timeout.Token));
        Assert.False(database.Reached);
        Assert.DoesNotContain(
            "deliberately-forbidden-provisioning-value",
            process.Output,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("insecure-issuer")]
    [InlineData("duplicate-subjects")]
    [InlineData("sales-password")]
    public async Task DemoSetup_WithAnInvalidInput_FailsBeforeCreatingTablesOrLogins(string fault)
    {
        var logins = await ApiHostLogins.CreateAsync(postgres);
        await using var process = new ChildHost(
            typeof(DemoComposition).Assembly,
            DemoSetupEnvironment(logins, fault),
            "--initialize-demo"
        );
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        Assert.NotEqual(0, await process.WaitForExitAsync(timeout.Token));
        await using var database = new NpgsqlConnection(logins.Owner);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            """
            SELECT to_regclass('access.users') IS NULL AND to_regclass('inventory.stock_availability') IS NULL
                AND to_regclass('sales.customer_profiles') IS NULL
                AND NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname IN (@access, @sales, @inventory))
            """,
            database
        );
        command.Parameters.AddWithValue(
            "access",
            new NpgsqlConnectionStringBuilder(logins.Access).Username!
        );
        command.Parameters.AddWithValue(
            "sales",
            new NpgsqlConnectionStringBuilder(logins.Sales).Username!
        );
        command.Parameters.AddWithValue(
            "inventory",
            new NpgsqlConnectionStringBuilder(logins.Inventory).Username!
        );
        Assert.Equal(true, await command.ExecuteScalarAsync(Token));
    }

    // The paired control for the invalid inputs above, and the documented handoff: the finite
    // setup needs no OIDC, and the HTTP host serves the rows it seeded on the logins it created.
    [Fact]
    public async Task DemoSetup_WithoutOidcSettings_SeedsTheRowsTheHttpHostThenServes()
    {
        var logins = await ApiHostLogins.CreateAsync(postgres);
        await using (
            var process = new ChildHost(
                typeof(DemoComposition).Assembly,
                DemoSetupEnvironment(logins, fault: null),
                "--initialize-demo"
            )
        )
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            Assert.True(await process.WaitForExitAsync(timeout.Token) == 0, process.Output);
        }

        await using var app = await ApiHost.StartAsync(
            postgres,
            logins: logins,
            initialize: false,
            provision: false
        );
        using var client = app.GetTestClient();
        using var request = app.Request(
            "/organizations/north-supply/identity",
            "https://identity.test"
        );
        using var admitted = await client.SendAsync(request, Token);
        admitted.EnsureSuccessStatusCode();
        Assert.Equal(
            new TenantIdentityResponse(ActorKind.Human, "application-alpha", "wholesale-alpha"),
            await admitted.Content.ReadFromJsonAsync<TenantIdentityResponse>(Token)
        );
        Assert.Equal(
            7,
            (
                await client.GetFromJsonAsync<CatalogResponse>(
                    "/organizations/south-supply/catalog",
                    Token
                )
            )!
                .Stock
                .AvailableQuantity
        );
    }

    // One input set for the finite setup; each fault changes exactly one of its values.
    internal static Dictionary<string, string> DemoSetupEnvironment(
        ApiHostLogins logins,
        string? fault
    ) =>
        new()
        {
            ["ConnectionStrings__Setup"] = logins.Owner,
            ["ConnectionStrings__Access"] = logins.Access,
            ["ConnectionStrings__Sales"] =
                fault == "sales-password"
                    ? new NpgsqlConnectionStringBuilder(logins.Sales)
                    {
                        Password = null,
                    }.ConnectionString
                    : logins.Sales,
            ["ConnectionStrings__Inventory"] = logins.Inventory,
            ["Oidc__Authority"] = "",
            ["Oidc__ClientId"] = "",
            ["Oidc__ClientSecret"] = "",
            ["DemoIdentity__Issuer"] =
                fault == "insecure-issuer" ? "http://identity.test" : "https://identity.test",
            ["DemoIdentity__AlphaSubject"] = "shared-subject",
            ["DemoIdentity__BetaSubject"] =
                fault == "partial" ? ""
                : fault == "duplicate-subjects" ? "shared-subject"
                : "beta-subject",
        };
}
