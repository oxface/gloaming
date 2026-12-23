using System.Text.Json;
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
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: the Messaging outbox and RabbitMQ on the worker's restricted Sales login.
// Protects: the routes the worker claims, its queue check and its login check.
public sealed class SalesDispatchTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
    : IClassFixture<PostgreSqlFixture>,
        IClassFixture<RabbitMqFixture>
{
    private static StartStockReservationOrder Request() =>
        ReservationTests.Request(Guid.NewGuid(), Guid.NewGuid());

    // The unselected row is older than the reservation command, so a dispatcher registered
    // without its route keys claims it first.
    [Fact(Timeout = 60_000)]
    public async Task RunRoleLeavesAnUnselectedRouteUnclaimedWhileStockPublicationProgresses()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        await WorkflowProof.SqlAsync(
            proof.SalesConnection,
            """
            INSERT INTO sales.outbox_messages (message_id, route_key, message_name, schema_version, payload, tenant_key, attempts)
            VALUES (gen_random_uuid(), 'unselected.destination', 'unselected.message', 1, '{}', 'wholesale-alpha', 0)
            """,
            token
        );
        await new ReservationProof(proof).StartAsync(Request(), token);
        await using var worker = Worker(proof.Environment, "run");
        await WorkflowProof.EventuallyAsync(
            async () =>
                await CountAsync(
                    proof,
                    "route_key = 'inventory.reserve-stock' AND dispatched_at IS NOT NULL",
                    token
                ) == 1,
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
    public async Task RealMandatoryPublicationFailureRetainsEnvelopeAndRetriesInAFreshScope()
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
        Assert.Equal(OutboxDispatchResult.Published, await DispatchAsync(worker, token));
        Assert.True(
            await proof.Broker.ReceiveReservationAsync(
                proof.Services.GetRequiredService<IServiceScopeFactory>(),
                token
            )
        );
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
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

    [Fact(Timeout = 60_000)]
    public async Task RunRoleRefusesMissingQueuesWithoutCreatingThemOrClaimingWork()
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
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        var missing = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
            channel.QueueDeclarePassiveAsync(
                proof.Environment["QueuePrefix"] + ".inventory.reserve-stock",
                token
            )
        );
        Assert.Equal((ushort)404, missing.ShutdownReason!.ReplyCode);
        Assert.Equal(1, await CountAsync(proof, "attempts = 0 AND dispatched_at IS NULL", token));
    }

    [Fact(Timeout = 60_000)]
    public async Task OutboxInspectionReadsBothTenantsWithoutBrokerAndLeavesClaimsUnchanged()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        var reservations = new ReservationProof(proof);
        await reservations.StartAsync(Request(), token);
        await reservations.StartAsync(Request(), token, WorkflowProof.Beta);
        var environment = proof.Environment;
        environment.Remove("ConnectionStrings__RabbitMq");
        await using var inspection = Worker(environment, "inspect-sales-outbox");
        Assert.True(await inspection.WaitForExitAsync(token) == 0, inspection.Output);
        var expected = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["inventory.reserve-stock"] = 2,
            ["inventory.release-reservation"] = 0,
        };

        var lines = inspection.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (string line in lines)
        {
            using var document = JsonDocument.Parse(line);
            var result = document.RootElement;
            var route = Assert.IsType<string>(result.GetProperty("RouteKey").GetString());
            Assert.True(
                expected.Remove(route, out long count),
                $"Unexpected or repeated route: {route}"
            );
            var backlog = result.GetProperty("Backlog");
            Assert.Equal(count, backlog.GetProperty("Pending").GetInt64());
            Assert.Equal(count, backlog.GetProperty("Eligible").GetInt64());
            Assert.Equal(0, backlog.GetProperty("Leased").GetInt64());
        }

        Assert.Empty(expected);
        Assert.Equal(
            2,
            await CountAsync(proof, "attempts = 0 AND revision = 0 AND lease_token IS NULL", token)
        );
        Assert.DoesNotContain("Payload", inspection.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TenantKey", inspection.Output, StringComparison.OrdinalIgnoreCase);
    }

    // The clauses of the shared login check that no API login test covers. WorkflowRecoveryTests
    // shows that the worker's roles run the check before business work.
    [Theory(Timeout = 60_000)]
    [InlineData("GRANT SELECT (display_name) ON sales.customer_profiles TO PUBLIC", "holds SELECT")]
    [InlineData("GRANT pg_read_all_data TO {role}", "member of pg_read_all_data")]
    [InlineData("ALTER ROLE {role} BYPASSRLS", "BYPASSRLS")]
    [InlineData(
        "ALTER TABLE sales.customer_profiles OWNER TO {role}; REVOKE ALL ON sales.customer_profiles FROM {role}",
        "owns sales.customer_profiles"
    )]
    [InlineData(
        "ALTER SCHEMA sales OWNER TO {role}; REVOKE CREATE ON SCHEMA sales FROM {role}",
        "owns or may create in schema sales"
    )]
    [InlineData(
        "ALTER DATABASE {database} OWNER TO {role}; REVOKE CREATE ON DATABASE {database} FROM {role}",
        "owns or may create in the database"
    )]
    [InlineData(
        "GRANT UPDATE (attempts) ON sales.outbox_messages TO {role} WITH GRANT OPTION",
        "holds a grant option on sales.outbox_messages"
    )]
    public async Task WorkerLoginCheckRefusesIndirectOrDelegableAuthority(
        string fault,
        string problem
    )
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        await WorkerLogins.VerifySalesAsync(proof.SalesLogin, token);
        using var identifiers = new NpgsqlCommandBuilder();
        var login = new NpgsqlConnectionStringBuilder(proof.SalesLogin);
        await WorkflowProof.SqlAsync(
            proof.SalesConnection,
            fault
                .Replace(
                    "{role}",
                    identifiers.QuoteIdentifier(login.Username!),
                    StringComparison.Ordinal
                )
                .Replace(
                    "{database}",
                    identifiers.QuoteIdentifier(login.Database!),
                    StringComparison.Ordinal
                ),
            token
        );

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkerLogins.VerifySalesAsync(proof.SalesLogin, token)
        );
        Assert.Contains(problem, refused.Message, StringComparison.Ordinal);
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
            new(TimeSpan.FromSeconds(10), TimeSpan.Zero)
        );
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<OutboxDispatchResult> DispatchAsync(
        ServiceProvider services,
        CancellationToken token
    )
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.DispatchNextAsync<SalesDbContext>(token);
    }

    private static ChildHost Worker(Dictionary<string, string> environment, string role) =>
        new(typeof(WorkflowComposition).Assembly, environment, "--role", role);

    private static Task<long> CountAsync(
        WorkflowProof proof,
        string condition,
        CancellationToken token
    ) =>
        WorkflowProof.CountAsync(
            proof.SalesConnection,
            $"SELECT count(*) FROM sales.outbox_messages WHERE {condition}",
            token
        );
}
