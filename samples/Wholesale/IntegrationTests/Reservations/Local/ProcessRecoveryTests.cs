using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Local;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local;

// Composes: Messaging workflows, inbox and outbox with EventSourcing across a killed process.
// Protects: Worker startup rules.
public sealed class ProcessRecoveryTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    public enum CrashCut
    {
        BeforeInventoryIntakeCommit = 1,
        AfterInventoryEffectBeforeCommandAcknowledgment = 2,
        AfterSalesReplyIntakeBeforeReplyAcknowledgment = 3,
    }

    [Fact]
    public async Task StartupRequiresFiniteSetupAndNeverCreatesOrSeedsBusinessStorage()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        string sales = await postgres.CreateDatabaseAsync(token),
            inventory = await postgres.CreateDatabaseAsync(token);
        string salesLogin = TestLogins.New(sales, "local_sales_"),
            inventoryLogin = TestLogins.New(inventory, "local_inventory_");
        var environment = DemoOrganizations.Admit(
            new()
            {
                ["Transport"] = "local",
                ["ConnectionStrings__Sales"] = salesLogin,
                ["ConnectionStrings__Inventory"] = inventoryLogin,
            }
        );
        await using (
            var missing = new ChildHost(
                typeof(LocalWorkflowComposition).Assembly,
                environment,
                "--role",
                "run"
            )
        )
        {
            // Before setup the login does not exist, so the startup check cannot connect.
            Assert.NotEqual(0, await missing.WaitForExitAsync(token));
            Assert.Contains("28P01", missing.Output, StringComparison.Ordinal);
        }

        Assert.Equal(
            0,
            await LocalWorkflowProof.CountAsync(
                sales,
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'sales'",
                token
            )
        );
        var setupEnvironment = new Dictionary<string, string>(environment)
        {
            ["ConnectionStrings__SalesSetup"] = sales,
            ["ConnectionStrings__InventorySetup"] = inventory,
        };
        await using (
            var setup = new ChildHost(
                typeof(LocalWorkflowComposition).Assembly,
                setupEnvironment,
                "--role",
                "setup"
            )
        )
        {
            Assert.True(await setup.WaitForExitAsync(token) == 0, setup.Output);
            Assert.Contains(
                "Local workflow schemas and logins ready.",
                setup.Output,
                StringComparison.Ordinal
            );
        }

        Assert.Equal(
            0,
            await LocalWorkflowProof.CountAsync(
                inventory,
                "SELECT count(*) FROM inventory.stock_reservations",
                token
            )
        );
        // Runtime roles hold only the restricted logins; the setup credentials are refused.
        await using (
            var leaked = new ChildHost(
                typeof(LocalWorkflowComposition).Assembly,
                setupEnvironment,
                "--role",
                "run"
            )
        )
        {
            Assert.NotEqual(0, await leaked.WaitForExitAsync(token));
            Assert.Contains(
                "Keep credentials other than ConnectionStrings:Sales, ConnectionStrings:Inventory out of the local workflow host.",
                leaked.Output,
                StringComparison.Ordinal
            );
        }

        await using var ready = new ChildHost(
            typeof(LocalWorkflowComposition).Assembly,
            environment,
            "--role",
            "run"
        );
        await ready.WaitForOutputAsync("Application started.", token);
        // The running relays reach each database only as its restricted login.
        Assert.Equal([TestLogins.Name(salesLogin)], await TestLogins.ObservedAsync(sales, token));
        Assert.Equal(
            [TestLogins.Name(inventoryLogin)],
            await TestLogins.ObservedAsync(inventory, token)
        );
        await ready.StopAsync(token);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("seed")]
    [InlineData("start")]
    public async Task RuntimeRolesRefuseTheSetupLoginBeforeBusinessWork(string role)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        // The migrated databases' owner, which is the container's superuser.
        var environment = DemoOrganizations.Admit(
            new()
            {
                ["Transport"] = "local",
                ["ConnectionStrings__Sales"] = proof.Sales,
                ["ConnectionStrings__Inventory"] = proof.Inventory,
            }
        );
        string stock = Guid.NewGuid().ToString("D");
        await using var child = new ChildHost(
            typeof(LocalWorkflowComposition).Assembly,
            environment,
            "--role",
            role,
            "--StockId",
            stock,
            "--OrderId",
            Guid.NewGuid().ToString("D"),
            "--FirstStockId",
            stock,
            "--SecondStockId",
            Guid.NewGuid().ToString("D")
        );
        Assert.NotEqual(0, await child.WaitForExitAsync(token));
        Assert.Contains(
            "login is not restricted to its declared privileges",
            child.Output,
            StringComparison.Ordinal
        );
        Assert.Contains("superuser", child.Output, StringComparison.Ordinal);
        Assert.Equal(
            0,
            await LocalWorkflowProof.CountAsync(
                proof.Inventory,
                "SELECT count(*) FROM inventory.event_streams",
                token
            )
        );
        Assert.Equal(
            0,
            await LocalWorkflowProof.CountAsync(
                proof.Sales,
                "SELECT count(*) FROM sales.workflow_instances",
                token
            )
        );
    }

    [Theory]
    [InlineData(CrashCut.BeforeInventoryIntakeCommit)]
    [InlineData(CrashCut.AfterInventoryEffectBeforeCommandAcknowledgment)]
    [InlineData(CrashCut.AfterSalesReplyIntakeBeforeReplyAcknowledgment)]
    public async Task KilledMonolithRecoversRetainedWorkWithoutRepeatingBusinessEffects(
        CrashCut cut
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        Guid first = await proof.SeedAsync(token),
            second = await proof.SeedAsync(token);
        var started = await proof.StartAsync(LocalWorkflowProof.Request(first, second), token);
        await using var barrier = await LocalDeliveryBarrier.HoldAsync(proof, cut, token);
        await using var original = new ChildHost(
            typeof(LocalWorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );
        await original.WaitForOutputAsync("Application started.", token);
        await barrier.WaitAsync(blocked: true, token);
        if (cut == CrashCut.BeforeInventoryIntakeCommit)
        {
            Assert.Equal(
                0,
                await LocalWorkflowProof.CountAsync(
                    proof.Inventory,
                    "SELECT count(*) FROM inventory.inbox_messages",
                    token
                )
            );
            Assert.Equal(0, (await proof.StockAsync(first, token)).Reserved);
        }
        else
        {
            await LocalWorkflowProof.EventuallyAsync(
                async () => (await proof.StockAsync(first, token)).Reserved == 2,
                token
            );
        }

        await original.KillAsync(token);
        await barrier.ReleaseAsync(token);
        await barrier.WaitAsync(blocked: false, token);
        if (cut == CrashCut.BeforeInventoryIntakeCommit)
            Assert.Equal(
                0,
                await LocalWorkflowProof.CountAsync(
                    proof.Inventory,
                    "SELECT count(*) FROM inventory.inbox_messages",
                    token
                )
            );

        await using var replacement = new ChildHost(
            typeof(LocalWorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );
        await replacement.WaitForOutputAsync("Application started.", token);
        await LocalWorkflowProof.EventuallyAsync(
            async () =>
                (await proof.ReadAsync(started.OrderId, token)).Status
                == StockReservationOrderStatus.Reserved,
            token
        );
        // Wait for the real lease clock and surviving relays to acknowledge every retained delivery.
        await LocalWorkflowProof.EventuallyAsync(
            async () =>
                await LocalWorkflowProof.CountAsync(
                    proof.Sales,
                    "SELECT count(*) FROM sales.outbox_messages WHERE dispatched_at IS NULL",
                    token
                ) == 0
                && await LocalWorkflowProof.CountAsync(
                    proof.Inventory,
                    "SELECT count(*) FROM inventory.outbox_messages WHERE dispatched_at IS NULL",
                    token
                ) == 0,
            token
        );
        await replacement.StopAsync(token);

        Assert.Equal(3, (await proof.ReadAsync(started.OrderId, token)).Version);
        foreach (Guid stock in new[] { first, second })
        {
            var state = await proof.StockAsync(stock, token);
            Assert.Equal(5, state.OnHand);
            Assert.Equal(2, state.Reserved);
            Assert.Equal(3, state.Version);
        }

        Assert.Equal(
            2,
            await LocalWorkflowProof.CountAsync(
                proof.Inventory,
                "SELECT count(*) FROM inventory.stock_reservations",
                token
            )
        );
        Assert.Equal(
            2,
            await LocalWorkflowProof.CountAsync(
                proof.Inventory,
                "SELECT count(*) FROM inventory.inbox_messages",
                token
            )
        );
        Assert.Equal(
            2,
            await LocalWorkflowProof.CountAsync(
                proof.Sales,
                "SELECT count(*) FROM sales.inbox_messages",
                token
            )
        );
        bool replyCut = cut == CrashCut.AfterSalesReplyIntakeBeforeReplyAcknowledgment;
        Assert.True(
            await LocalWorkflowProof.CountAsync(
                replyCut ? proof.Inventory : proof.Sales,
                $"SELECT count(*) FROM {(replyCut ? "inventory" : "sales")}.outbox_messages WHERE attempts >= 2",
                token
            ) > 0
        );
    }
}
