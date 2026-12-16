using Gloaming.Samples.Wholesale.Api;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Protects: finite setup input and runtime credential checks.
public sealed partial class CompositionTests
{
    [Theory]
    [InlineData("ConnectionStrings__Setup")]
    [InlineData("ConnectionStrings__Inventory")]
    [InlineData("Parameters__postgres-password")]
    public async Task HttpHostRejectsOtherCredentialsBeforeOpeningRuntimeConnections(string key)
    {
        var environment = new Dictionary<string, string>
        {
            ["ConnectionStrings__Access"] =
                "Host=127.0.0.1;Port=1;Database=unused;Username=runtime",
            ["ConnectionStrings__Sales"] = "Host=127.0.0.1;Port=1;Database=unused;Username=runtime",
            ["ConnectionStrings__Setup"] = "",
            ["Parameters__postgres-password"] = "",
        };
        environment[key] = "deliberately-forbidden-provisioning-value";
        await using var process = new ChildHost(typeof(DemoComposition).Assembly, environment);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        Assert.NotEqual(0, await process.WaitForExitAsync(timeout.Token));
        Assert.Contains(
            "Keep credentials other than ConnectionStrings:Access, ConnectionStrings:Sales out of the HTTP host.",
            process.StandardError,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain(
            "deliberately-forbidden-provisioning-value",
            process.StandardError,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("Now listening", process.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("partial", "Configure a HTTPS DemoIdentity:Issuer")]
    [InlineData("insecure-issuer", "Configure a HTTPS DemoIdentity:Issuer")]
    [InlineData("duplicate-subjects", "Configure a HTTPS DemoIdentity:Issuer")]
    [InlineData(
        "sales-password",
        "Give ConnectionStrings:Sales a runtime login name and a nonempty password."
    )]
    public async Task InvalidDemoSetupInputsFailBeforeCreatingSchemaOrLogins(
        string fault,
        string message
    )
    {
        var logins = await NewLoginsAsync();
        await using var process = new ChildHost(
            typeof(DemoComposition).Assembly,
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
                ["DemoIdentity__Issuer"] =
                    fault == "insecure-issuer" ? "http://identity.test" : "https://identity.test",
                ["DemoIdentity__AlphaSubject"] = "alpha-subject",
                ["DemoIdentity__BetaSubject"] =
                    fault == "partial" ? ""
                    : fault == "duplicate-subjects" ? "alpha-subject"
                    : "beta-subject",
            },
            "--initialize-demo"
        );
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        Assert.NotEqual(0, await process.WaitForExitAsync(timeout.Token));
        Assert.Contains(message, process.StandardError);
        Assert.DoesNotContain("demo initialized", process.StandardOutput);

        await using var database = new NpgsqlConnection(logins.Owner);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            """
            SELECT to_regclass('access.users') IS NULL AND to_regclass('inventory.stock_availability') IS NULL
                AND to_regclass('sales.customer_profiles') IS NULL
                AND NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname IN (@access, @sales))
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
        Assert.Equal(true, await command.ExecuteScalarAsync(Token));
    }
}
