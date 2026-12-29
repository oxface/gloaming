using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: the Messaging outbox and RabbitMQ on the worker's restricted Sales login.
// Protects: the routes the worker claims, and its queue and storage checks.
public sealed class SalesDispatchTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
{
    private static StartStockReservationOrder Request() =>
        ReservationTests.Request(Guid.NewGuid(), Guid.NewGuid());

    // The unselected row is older than the reservation command, so a dispatcher registered
    // without its route keys claims it first.
    [Fact(Timeout = 60_000)]
    public async Task BrokerRunRole_WithAnUnselectedRouteQueuedFirst_ClaimsOnlyTheReservationCommand()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        await Sql.ExecuteAsync(
            proof.SalesConnection,
            """
            INSERT INTO sales.outbox_messages (message_id, route_key, message_name, schema_version, payload, tenant_key, attempts)
            VALUES (gen_random_uuid(), 'unselected.destination', 'unselected.message', 1, '{}', 'wholesale-alpha', 0)
            """,
            token
        );
        await new ReservationProof(proof).StartAsync(Request(), token);
        await using var worker = Worker(proof.Environment, "run");
        await worker.WaitWhileRunningAsync(
            cancellation =>
                Wait.EventuallyAsync(
                    async waiting =>
                        await CountAsync(
                            proof,
                            "route_key = 'inventory.reserve-stock' AND dispatched_at IS NOT NULL",
                            waiting
                        ) == 1,
                    TimeSpan.FromSeconds(30),
                    cancellation
                ),
            token
        );
        await worker.StopAsync(token);
        Assert.Equal(
            1,
            await CountAsync(
                proof,
                "route_key = 'unselected.destination' AND attempts = 0 AND revision = 0 AND lease_token IS NULL AND lease_until IS NULL AND dispatched_at IS NULL",
                token
            )
        );
    }

    [Fact(Timeout = 60_000)]
    public async Task Publication_ReturnedForAMissingQueue_KeepsTheMessageForALaterAttempt()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        var started = await new ReservationProof(proof).StartAsync(Request(), token);
        await using var worker = DispatchServices(proof);
        await using var connection = await new ConnectionFactory
        {
            Uri = new Uri(rabbit.ConnectionString),
        }.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        string queue = proof.Environment["QueuePrefix"] + ".inventory.reserve-stock";
        await channel.QueueDeleteAsync(queue, cancellationToken: token);
        var failure = Assert.IsType<PublishReturnException>(
            await RecordedFailures.OfAsync(() => DispatchAsync(worker, token))
        );
        Assert.True(failure.IsReturn);
        Assert.Equal(312, failure.ReplyCode);
        Assert.Equal(queue, failure.RoutingKey);
        Assert.Equal(
            1,
            await CountAsync(
                proof,
                "attempts = 1 AND dispatched_at IS NULL AND lease_token IS NULL AND lease_until IS NULL",
                token
            )
        );

        await proof.Broker.SetupAsync(token);
        Assert.Equal(new OutboxDispatchResult(1, 0, 0), await DispatchAsync(worker, token));
        Assert.True(
            await proof.Broker.ReceiveReservationAsync(
                proof.Services.GetRequiredService<IServiceScopeFactory>(),
                token
            )
        );
        Assert.Equal(
            1,
            await Sql.CountAsync(
                proof.InventoryConnection,
                $"SELECT count(*) FROM inventory.inbox_messages WHERE correlation_id = '{started.OrderId:D}'",
                token
            )
        );
        Assert.Equal(
            1,
            await CountAsync(proof, "attempts = 2 AND dispatched_at IS NOT NULL", token)
        );
    }

    private static readonly string[] QueueRoutes =
    [
        "inventory.reserve-stock",
        "inventory.release-reservation",
        "inventory.reservation-outcomes",
    ];

    // The run role's own check, which needs no database. The next case shows that the role runs it
    // before it claims a message.
    [Theory(Timeout = 60_000)]
    [InlineData("inventory.reserve-stock")]
    [InlineData("inventory.release-reservation")]
    [InlineData("inventory.reservation-outcomes")]
    public async Task QueueCheck_WithOneQueueMissing_IsRefused(string route)
    {
        var token = TestContext.Current.CancellationToken;
        string prefix = "proof." + Guid.NewGuid().ToString("N");
        await using var broker = await WorkflowBroker.OpenAsync(
            rabbit.ConnectionString,
            prefix,
            token
        );
        await using var connection = await new ConnectionFactory
        {
            Uri = new Uri(rabbit.ConnectionString),
        }.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        try
        {
            await broker.SetupAsync(token);
            await broker.RequireQueuesAsync(token);
            await channel.QueueDeleteAsync(prefix + "." + route, cancellationToken: token);

            var missing = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
                broker.RequireQueuesAsync(token)
            );
            Assert.Equal((ushort)404, missing.ShutdownReason!.ReplyCode);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            foreach (string queue in QueueRoutes)
                await channel.QueueDeleteAsync(
                    prefix + "." + queue,
                    cancellationToken: cleanup.Token
                );
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task BrokerRunRole_WithItsQueuesMissing_ExitsWithoutCreatingAQueueOrClaimingAMessage()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        await new ReservationProof(proof).StartAsync(Request(), token);
        await proof.DeleteQueuesAsync(token);
        await using (var worker = Worker(proof.Environment, "run"))
            Assert.NotEqual(0, await worker.WaitForExitAsync(token));

        await using var connection = await new ConnectionFactory
        {
            Uri = new Uri(rabbit.ConnectionString),
        }.CreateConnectionAsync(token);
        foreach (string route in QueueRoutes)
        {
            // The broker closes a channel that asks for a missing queue.
            await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
            var missing = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
                channel.QueueDeclarePassiveAsync(
                    proof.Environment["QueuePrefix"] + "." + route,
                    token
                )
            );
            Assert.Equal((ushort)404, missing.ShutdownReason!.ReplyCode);
        }

        Assert.Equal(1, await CountAsync(proof, "attempts = 0 AND dispatched_at IS NULL", token));
    }

    // The host compares its tables after it has found its queues, so this case needs the broker.
    // WorkerRoleTests has the local host's case, for both modules.
    [Fact(Timeout = 60_000)]
    public async Task BrokerRunRole_WithAnOutboxThatLacksAnIndex_ExitsNamingTheTable()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        await Sql.ExecuteAsync(
            proof.SalesConnection,
            "DROP INDEX sales.outbox_messages_available_at_queued_at_message_id_idx",
            token
        );
        await using var worker = Worker(proof.Environment, "run");

        Assert.NotEqual(0, await worker.WaitForExitAsync(token));
        Assert.Contains(
            "outbox table sales.outbox_messages",
            worker.Output,
            StringComparison.Ordinal
        );
    }

    // A Sales dispatcher on the worker's login, because the proof's own services hold the
    // owner's connection.
    private static ServiceProvider DispatchServices(WorkflowProof proof)
    {
        var services = new ServiceCollection();
        RecordedFailures.Install(services);
        services.AddTenantContext();
        services.AddSalesDatabase(proof.SalesLogin);
        services.AddSingleton(proof.Broker);
        services.AddPostgresOutboxDispatcher<SalesDbContext, SalesCommandPublisher>(
            SalesDbContext.Outbox,
            new() { LeaseDuration = TimeSpan.FromSeconds(10), RetryDelay = TimeSpan.Zero }
        );
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<OutboxDispatchResult> DispatchAsync(
        ServiceProvider services,
        CancellationToken token
    )
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.DispatchOneAsync<SalesDbContext>(token);
    }

    private static ChildHost Worker(Dictionary<string, string> environment, string role) =>
        new(typeof(WorkflowComposition).Assembly, environment, "--role", role);

    private static Task<long> CountAsync(
        WorkflowProof proof,
        string condition,
        CancellationToken token
    ) =>
        Sql.CountAsync(
            proof.SalesConnection,
            $"SELECT count(*) FROM sales.outbox_messages WHERE {condition}",
            token
        );
}
