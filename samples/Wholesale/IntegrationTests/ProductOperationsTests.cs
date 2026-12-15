using System.Text.Json;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Worker.Maintenance;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// Composes: EventSourcing and Messaging in the product commands.
// Protects: product setup and Worker operations.
public sealed class ProductOperationsTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task CanonicalProductSetupAndWorkerOperationsPersistInventoryStateWithoutRepliesAndRejectStaleCommands()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(180));
        var token = deadline.Token;
        var connection = await postgres.CreateDatabaseAsync(token);
        string inventory = await SetUpAsync(connection, token);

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
                ["ConnectionStrings__Inventory"] = inventory,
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

    [Theory]
    [InlineData("open")]
    [InlineData("read")]
    public async Task InventoryOperationsRefuseTheSetupLoginBeforeBusinessWork(string operation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(180));
        var token = deadline.Token;
        var connection = await postgres.CreateDatabaseAsync(token);
        _ = await SetUpAsync(connection, token);

        var id = Guid.NewGuid();
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(
                path,
                JsonSerializer.Serialize(
                    new
                    {
                        id,
                        stockItemId = Guid.NewGuid(),
                        stockingLocationId = Guid.NewGuid(),
                        baseUnitCode = "EA",
                    }
                ),
                token
            );
            long before = await StreamsAsync();
            // The database owner, which is the container's superuser.
            await using var child = new ChildHost(
                typeof(BusinessOperations).Assembly,
                new()
                {
                    ["ConnectionStrings__Inventory"] = connection,
                    ["Organization"] = "wholesale-alpha",
                    ["Operation"] = operation,
                    ["Input"] = path,
                    ["Id"] = id.ToString("D"),
                },
                "--role",
                "inventory"
            );
            int exit = await child.WaitForExitAsync(token);
            Assert.True(exit is not 0 and not 2, child.Output);
            Assert.Contains(
                "login is not restricted to its declared privileges",
                child.Output,
                StringComparison.Ordinal
            );
            Assert.Contains("superuser", child.Output, StringComparison.Ordinal);
            Assert.Equal(before, await StreamsAsync());
        }
        finally
        {
            File.Delete(path);
        }

        async Task<long> StreamsAsync()
        {
            await using var database = new NpgsqlConnection(connection);
            await database.OpenAsync(token);
            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM inventory.event_streams",
                database
            );
            return (long)(await count.ExecuteScalarAsync(token))!;
        }
    }

    // The canonical product setup: the API's finite setup migrates every module and creates its
    // two logins; the worker's finite local setup then creates the worker's logins. Returns the
    // Inventory login the operator commands run on.
    private static async Task<string> SetUpAsync(string connection, CancellationToken token)
    {
        await using (
            var api = new ChildHost(
                typeof(DemoComposition).Assembly,
                new()
                {
                    ["ConnectionStrings__Setup"] = connection,
                    ["ConnectionStrings__Access"] = TestLogins.New(
                        connection,
                        "operations_access_"
                    ),
                    ["ConnectionStrings__Sales"] = TestLogins.New(connection, "operations_sales_"),
                },
                "--initialize-demo"
            )
        )
            Assert.True(await api.WaitForExitAsync(token) == 0, api.Output);

        string inventory = TestLogins.New(connection, "operations_inventory_");
        await using (
            var worker = new ChildHost(
                typeof(BusinessOperations).Assembly,
                DemoOrganizations.Admit(
                    new()
                    {
                        ["Transport"] = "local",
                        ["ConnectionStrings__SalesSetup"] = connection,
                        ["ConnectionStrings__InventorySetup"] = connection,
                        ["ConnectionStrings__Sales"] = TestLogins.New(
                            connection,
                            "operations_workflow_"
                        ),
                        ["ConnectionStrings__Inventory"] = inventory,
                    }
                ),
                "--role",
                "setup"
            )
        )
            Assert.True(await worker.WaitForExitAsync(token) == 0, worker.Output);

        return inventory;
    }
}
