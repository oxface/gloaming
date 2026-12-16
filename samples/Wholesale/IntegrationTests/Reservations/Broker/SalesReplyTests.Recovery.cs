using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: Messaging workflows, inbox, outbox and RabbitMQ under Persistence RLS across
// processes.
public sealed partial class SalesReplyTests
{
    [Fact(Timeout = 90_000)]
    public async Task RealBrokerRepliesAndRestrictedDispatcherCompleteReservationThroughTheRlsWorker()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using var proof = await SalesReplyProof.CreateAsync(postgres, rabbit, token);
        Guid first = await proof.Workflow.SeedAsync(token);
        Guid second = await proof.Workflow.SeedAsync(token);
        var started = await proof.Reservations.StartAsync(
            ReservationTests.Request(first, second),
            token
        );
        string dispatch = new NpgsqlConnectionStringBuilder(proof.Workflow.SalesConnection)
        {
            Username = "dispatch_" + Guid.NewGuid().ToString("N"),
            Password = "a29-dispatch",
        }.ConnectionString;
        await using (
            var setup = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                new()
                {
                    ["ConnectionStrings__SalesDispatchSetup"] = proof.Workflow.SalesConnection,
                    ["ConnectionStrings__SalesDispatch"] = dispatch,
                },
                "--role",
                "setup-sales-dispatch"
            )
        )
            Assert.True(await setup.WaitForExitAsync(token) == 0, setup.Output);

        await using var dispatcher = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            new()
            {
                ["ConnectionStrings__SalesDispatch"] = dispatch,
                ["ConnectionStrings__RabbitMq"] = proof.Workflow.Environment[
                    "ConnectionStrings__RabbitMq"
                ],
                ["QueuePrefix"] = proof.Workflow.Environment["QueuePrefix"],
                ["Parameters__postgres-password"] = "",
            },
            "--role",
            "dispatch-sales"
        );
        await using var processor = proof.StartWorker();
        await dispatcher.WaitForOutputAsync("Application started", token);
        await processor.WaitForOutputAsync("Application started", token);
        var scopes = proof.Workflow.Services.GetRequiredService<IServiceScopeFactory>();
        foreach (
            var expected in new[]
            {
                StockReservationOrderStatus.AwaitingSecond,
                StockReservationOrderStatus.Reserved,
            }
        )
        {
            await WorkflowProof.EventuallyAsync(
                () => proof.Workflow.Broker.ReceiveReservationAsync(scopes, token),
                token
            );
            Assert.Equal(
                InboxProcessingResult.Processed,
                await proof.Workflow.ProcessAsync<InventoryDbContext>(
                    StockReservationAdmission.Subscription,
                    token
                )
            );
            Assert.Equal(
                OutboxDispatchResult.Published,
                await proof.Workflow.DispatchAsync<InventoryDbContext>(token)
            );
            Assert.True(await proof.Workflow.Broker.ReceiveReservationReplyAsync(scopes, token));
            await WorkflowProof.EventuallyAsync(
                async () =>
                    (await proof.Reservations.ReadAsync(started.OrderId, token))!.Status
                    == expected,
                token
            );
        }

        await processor.StopAsync(token);
        await dispatcher.StopAsync(token);
        Assert.Equal(3, (await proof.Reservations.ReadAsync(started.OrderId, token))!.Version);
        Assert.Equal(
            2,
            await proof.CountAsync(
                "SELECT count(*) FROM sales.inbox_messages WHERE processed_at IS NOT NULL",
                token
            )
        );
        Assert.Equal(
            2,
            await proof.CountAsync(
                "SELECT count(*) FROM sales.outbox_messages WHERE dispatched_at IS NOT NULL",
                token
            )
        );
        Assert.Equal(
            1,
            await proof.CountAsync(
                "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'sales' AND c.relname = 'outbox_messages' AND c.relrowsecurity",
                token
            )
        );
    }
}
