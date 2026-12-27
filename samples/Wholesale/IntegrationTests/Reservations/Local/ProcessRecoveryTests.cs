using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Local;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local;

// Composes: Messaging workflows, inbox and outbox with EventSourcing across a killed process.
// Protects: Worker startup rules.
public sealed class ProcessRecoveryTests(PostgreSqlFixture postgres)
{
    public enum CrashCut
    {
        BeforeInventoryIntakeCommit = 1,
        AfterInventoryEffectBeforeCommandAcknowledgment = 2,
        AfterSalesReplyIntakeBeforeReplyAcknowledgment = 3,
    }

    [Fact]
    public async Task LocalRunRole_OnRestrictedLogins_StartsOnlyAfterTheSetupRoleHasRun()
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
        }

        Assert.Equal(
            0,
            await Sql.CountAsync(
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
        }

        Assert.Equal(
            0,
            await Sql.CountAsync(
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
        }

        Assert.Equal(
            0,
            await Sql.CountAsync(sales, "SELECT count(*) FROM sales.workflow_instances", token)
        );

        await using var ready = new ChildHost(
            typeof(LocalWorkflowComposition).Assembly,
            environment,
            "--role",
            "run"
        );
        // The restricted logins alone are enough to start the relays: one claims this row.
        await QueueClaimableMessageAsync(sales, token);
        await ready.WaitWhileRunningAsync(
            cancellation =>
                Wait.EventuallyAsync(
                    async waiting =>
                        await Sql.CountAsync(
                            sales,
                            "SELECT count(*) FROM sales.outbox_messages WHERE attempts > 0",
                            waiting
                        ) == 1,
                    TimeSpan.FromSeconds(30),
                    cancellation
                ),
            token
        );
        await ready.StopAsync(token);
    }

    // The row waits before the role starts, so a relay that ran before the login check would claim it.
    [Fact]
    public async Task LocalRunRole_OnTheSetupLogin_ExitsBeforeClaimingAMessage()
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
        await QueueClaimableMessageAsync(proof.Sales, token);
        await using var child = new ChildHost(
            typeof(LocalWorkflowComposition).Assembly,
            environment,
            "--role",
            "run"
        );
        Assert.NotEqual(0, await child.WaitForExitAsync(token));
        Assert.Equal(
            1,
            await Sql.CountAsync(
                proof.Sales,
                "SELECT count(*) FROM sales.outbox_messages WHERE attempts = 0",
                token
            )
        );
    }

    private static Task QueueClaimableMessageAsync(string sales, CancellationToken token) =>
        Sql.ExecuteAsync(
            sales,
            """
            INSERT INTO sales.outbox_messages (message_id, route_key, message_name, schema_version, payload, tenant_key, attempts)
            VALUES (gen_random_uuid(), 'inventory.reserve-stock', 'claimed.message', 1, '{}', 'wholesale-alpha', 0)
            """,
            token
        );

    // The seed reads StockId although the order's own stock IDs are configured beside it.
    [Fact]
    public async Task SeedRole_WithOrderStockIdsConfigured_SeedsItsOwnStock()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);
        Guid stock = Guid.NewGuid();
        await using var seed = new ChildHost(
            typeof(LocalWorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "seed",
            "--StockId",
            stock.ToString("D"),
            "--FirstStockId",
            Guid.NewGuid().ToString("D"),
            "--SecondStockId",
            Guid.NewGuid().ToString("D")
        );
        Assert.True(await seed.WaitForExitAsync(token) == 0, seed.Output);

        Assert.Equal(5, (await proof.StockAsync(stock, token)).OnHand);
        Assert.Equal(
            1,
            await Sql.CountAsync(
                proof.Inventory,
                "SELECT count(*) FROM inventory.event_streams",
                token
            )
        );
    }

    // Both databases are a listener. The control row reaches it, so only the lease stops the other
    // row; the order versions keep their valid default.
    [Theory]
    [InlineData("2", true)]
    [InlineData("soon", false)]
    public async Task LeaseSeconds_OnStartup_AllowsAConnectionOnlyWhenTheValueIsANumber(
        string lease,
        bool accepted
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var database = new ConnectionListener();
        await using var worker = new ChildHost(
            typeof(LocalWorkflowComposition).Assembly,
            DemoOrganizations.Admit(
                new()
                {
                    ["Transport"] = "local",
                    ["ConnectionStrings__Sales"] = database.Postgres,
                    ["ConnectionStrings__Inventory"] = database.Postgres,
                    ["LeaseSeconds"] = lease,
                }
            ),
            "--role",
            "run"
        );
        if (accepted)
        {
            await worker.WaitWhileRunningAsync(database.WaitForConnectionAsync, token);
            return;
        }

        Assert.NotEqual(0, await worker.WaitForExitAsync(token));
        Assert.False(database.Reached);
    }

    [Theory]
    [InlineData(CrashCut.BeforeInventoryIntakeCommit)]
    [InlineData(CrashCut.AfterInventoryEffectBeforeCommandAcknowledgment)]
    [InlineData(CrashCut.AfterSalesReplyIntakeBeforeReplyAcknowledgment)]
    public async Task DeliveryWork_WhenTheLocalWorkerIsKilled_IsCompletedOnceByItsReplacement(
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
        await original.WaitWhileRunningAsync(barrier.WaitForBlockedAsync, token);
        if (cut == CrashCut.BeforeInventoryIntakeCommit)
        {
            Assert.Equal(
                0,
                await Sql.CountAsync(
                    proof.Inventory,
                    "SELECT count(*) FROM inventory.inbox_messages",
                    token
                )
            );
            Assert.Equal(0, (await proof.StockAsync(first, token)).Reserved);
        }
        else
        {
            await original.WaitWhileRunningAsync(
                cancellation =>
                    Wait.EventuallyAsync(
                        async waiting => (await proof.StockAsync(first, waiting)).Reserved == 2,
                        TimeSpan.FromSeconds(60),
                        cancellation
                    ),
                token
            );
        }

        await original.KillAsync(token);
        await barrier.ReleaseAsync(token);
        await barrier.WaitForNoneBlockedAsync(token);
        if (cut == CrashCut.BeforeInventoryIntakeCommit)
            Assert.Equal(
                0,
                await Sql.CountAsync(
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
        await replacement.WaitWhileRunningAsync(
            cancellation =>
                Wait.EventuallyAsync(
                    async waiting =>
                        (await proof.ReadAsync(started.OrderId, waiting)).Status
                        == StockReservationOrderStatus.Reserved,
                    TimeSpan.FromSeconds(60),
                    cancellation
                ),
            token
        );
        // Wait for the real lease clock and surviving relays to acknowledge every retained delivery.
        await replacement.WaitWhileRunningAsync(
            cancellation =>
                Wait.EventuallyAsync(
                    async waiting =>
                        await Sql.CountAsync(
                            proof.Sales,
                            "SELECT count(*) FROM sales.outbox_messages WHERE dispatched_at IS NULL",
                            waiting
                        ) == 0
                        && await Sql.CountAsync(
                            proof.Inventory,
                            "SELECT count(*) FROM inventory.outbox_messages WHERE dispatched_at IS NULL",
                            waiting
                        ) == 0,
                    TimeSpan.FromSeconds(60),
                    cancellation
                ),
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
            await Sql.CountAsync(
                proof.Inventory,
                "SELECT count(*) FROM inventory.stock_reservations",
                token
            )
        );
        Assert.Equal(
            2,
            await Sql.CountAsync(
                proof.Inventory,
                "SELECT count(*) FROM inventory.inbox_messages",
                token
            )
        );
        Assert.Equal(
            2,
            await Sql.CountAsync(proof.Sales, "SELECT count(*) FROM sales.inbox_messages", token)
        );
        bool replyCut = cut == CrashCut.AfterSalesReplyIntakeBeforeReplyAcknowledgment;
        Assert.True(
            await Sql.CountAsync(
                replyCut ? proof.Inventory : proof.Sales,
                $"SELECT count(*) FROM {(replyCut ? "inventory" : "sales")}.outbox_messages WHERE attempts >= 2",
                token
            ) > 0
        );
    }
}
