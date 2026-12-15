using System.Text.Json;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Worker.Maintenance;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

public sealed class ProductOperationsTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task CanonicalProductSetupAndWorkerOperationsPersistInventoryStateWithoutRepliesAndRejectStaleCommands()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var connection = await postgres.CreateDatabaseAsync(token);
        await using (
            var setup = new ChildHost(
                typeof(DemoComposition).Assembly,
                new()
                {
                    ["ConnectionStrings__Setup"] = connection,
                    ["ConnectionStrings__Access"] = Login(connection, "operations_access_"),
                    ["ConnectionStrings__Sales"] = Login(connection, "operations_sales_"),
                },
                "--initialize-demo"
            )
        )
            Assert.True(await setup.WaitForExitAsync(token) == 0, setup.Output);

        const string role = "inventory";
        var id = Guid.NewGuid();
        var first = new
        {
            id,
            stockItemId = Guid.NewGuid(),
            stockingLocationId = Guid.NewGuid(),
            baseUnitCode = "EA",
        };
        var second = new
        {
            id,
            expectedVersion = 1,
            receipts = new[] { new { quantity = 5, deliveryReference = "DELIVERY" } },
        };
        await Command("open", first, 0);
        await Command("receive", second, 0);
        await Command("receive", second, 2);
        await Command(
            "issue",
            new
            {
                id,
                expectedVersion = 2,
                issues = new[] { new { quantity = 2 } },
            },
            0
        );
        // An operator issue is not a workflow request, so no Sales reply is staged for relays.
        await using (var database = new NpgsqlConnection(connection))
        {
            await database.OpenAsync(token);
            await using var outbox = new NpgsqlCommand(
                "SELECT count(*) FROM inventory.outbox_messages",
                database
            );
            Assert.Equal(0L, await outbox.ExecuteScalarAsync(token));
        }

        var environment = EnvironmentFor();
        environment["Operation"] = "read";
        environment["Id"] = id.ToString("D");
        await using (
            var read = new ChildHost(
                typeof(BusinessOperations).Assembly,
                environment,
                "--role",
                role
            )
        )
        {
            Assert.True(await read.WaitForExitAsync(token) == 0, read.Output);
            var current = JsonSerializer.Deserialize<JsonElement>(read.Output);
            Assert.Equal(3, current.GetProperty("version").GetInt64());
            Assert.Equal(3m, current.GetProperty("onHand").GetDecimal());
        }

        environment["Organization"] = "wholesale-beta";
        await using var foreign = new ChildHost(
            typeof(BusinessOperations).Assembly,
            environment,
            "--role",
            role
        );
        Assert.Equal(2, await foreign.WaitForExitAsync(token));
        Assert.Equal("null", foreign.Output.Trim());

        Dictionary<string, string> EnvironmentFor() =>
            new()
            {
                ["ConnectionStrings__Inventory"] = connection,
                ["Organization"] = "wholesale-alpha",
            };

        async Task Command(string operation, object input, int exit)
        {
            string path = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(input), token);
                var settings = EnvironmentFor();
                settings["Operation"] = operation;
                settings["Input"] = path;
                await using var child = new ChildHost(
                    typeof(BusinessOperations).Assembly,
                    settings,
                    "--role",
                    role
                );
                Assert.True(await child.WaitForExitAsync(token) == exit, child.Output);
                Assert.Equal(
                    exit == 0,
                    JsonSerializer
                        .Deserialize<JsonElement>(child.Output)
                        .GetProperty("committed")
                        .GetBoolean()
                );
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    // Finite setup creates the API's two restricted logins; PostgreSQL role names are server-wide.
    private static string Login(string owner, string prefix) =>
        new NpgsqlConnectionStringBuilder(owner)
        {
            Username = prefix + Guid.NewGuid().ToString("N"),
            Password = Guid.NewGuid().ToString("N"),
        }.ConnectionString;
}
