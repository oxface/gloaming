using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// Composes: Tenancy and Messaging workflow admission.
// Protects: configured Organization admission.
public sealed class OrganizationAdmissionTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    // Neither the demonstration Organizations nor this one are compiled into admission.
    private const string Configured = "acme-north";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private static readonly AdmittedOrganizations Admitted = new([Configured]);

    [Fact]
    public void EveryWorkflowMessageAdmissionAdmitsOnlyConfiguredOrganizations()
    {
        var admissions = new (
            string Name,
            Func<string, IncomingMessage> Message,
            Action<IncomingMessage> Validate
        )[]
        {
            ("stock-issue command", StockIssueCommand, message =>
                StockIssueMessageAdmission.Validate(message, Admitted)
            ),
            ("stock-issue reply", StockIssueReply, message =>
                StockIssueReplyAdmission.Validate(message, Admitted)
            ),
            ("reservation command", ReservationCommand, message =>
                StockReservationAdmission.Validate(message, Admitted)
            ),
            ("reservation outcome", ReservationOutcome, message =>
                StockReservationReplyAdmission.Validate(message, Admitted)
            ),
        };

        foreach (var admission in admissions)
        {
            admission.Validate(admission.Message(Configured));
            foreach (
                string organization in new[]
                {
                    DemoOrganizations.Alpha,
                    DemoOrganizations.Beta,
                    "ACME-NORTH",
                    " acme-north",
                }
            )
            {
                var refused = Record.Exception(() =>
                    admission.Validate(admission.Message(organization))
                );
                Assert.True(
                    refused is InvalidDataException,
                    $"{admission.Name} admitted unconfigured Organization '{organization}'."
                );
            }
        }
    }

    [Fact]
    public async Task SalesStartsWorkflowsOnlyForConfiguredOrganizations()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string sales = await postgres.CreateDatabaseAsync(token);
        string inventory = await postgres.CreateDatabaseAsync(token);
        var services = new ServiceCollection();
        services.AddSalesDatabase(sales);
        services.AddWorkflowDemo(inventory, Admitted);
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        await using (var setup = provider.CreateAsyncScope())
            await setup
                .ServiceProvider.GetRequiredService<SalesDbContext>()
                .Database.MigrateAsync(token);

        var request = new StartStockIssueRequest(
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            1,
            DateTimeOffset.UtcNow.AddHours(1)
        );
        var order = new StartStockReservationOrder(
            Guid.NewGuid(),
            new(Guid.NewGuid(), 2, 1),
            new(Guid.NewGuid(), 2, 1)
        );
        await using (var refused = Scope(provider, DemoOrganizations.Alpha))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                refused
                    .ServiceProvider.GetRequiredService<IStockIssueRequests>()
                    .StartAsync(request, token)
            );
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                refused
                    .ServiceProvider.GetRequiredService<IStockReservationOrders>()
                    .StartAsync(order, token)
            );
        }

        await using (var admitted = Scope(provider, Configured))
        {
            Assert.Equal(
                StockIssueRequestStatus.AwaitingReply,
                (
                    await admitted
                        .ServiceProvider.GetRequiredService<IStockIssueRequests>()
                        .StartAsync(request, token)
                ).Status
            );
            Assert.Equal(
                order.OrderId,
                (
                    await admitted
                        .ServiceProvider.GetRequiredService<IStockReservationOrders>()
                        .StartAsync(order, token)
                ).OrderId
            );
        }
    }

    [Fact]
    public void HostConfigurationBindsTheAdmittedSetAndRefusesAnEmptyOne()
    {
        var configured = AdmittedOrganizationsConfiguration.Read(
            Configuration(
                new()
                {
                    ["AdmittedOrganizations:0"] = Configured,
                    ["AdmittedOrganizations:1"] = "acme-south",
                }
            )
        );
        Assert.Equal(
            [Configured, "acme-south"],
            configured.Organizations.Select(organization => organization.Value)
        );
        Assert.True(configured.Admits("acme-south"));
        Assert.False(configured.Admits(DemoOrganizations.Alpha));

        var missing = Assert.Throws<InvalidOperationException>(() =>
            AdmittedOrganizationsConfiguration.Read(Configuration([]))
        );
        Assert.Equal("Configure AdmittedOrganizations.", missing.Message);
    }

    [Fact]
    public void OperatorRolesSelectOnlyAnAdmittedOrganization()
    {
        var admitted = new AdmittedOrganizations([Configured, "acme-south"]);
        Assert.Equal(
            Configured,
            AdmittedOrganizationsConfiguration.SelectOrganization(Configuration([]), admitted).Value
        );
        Assert.Equal(
            "acme-south",
            AdmittedOrganizationsConfiguration
                .SelectOrganization(
                    Configuration(new() { ["Organization"] = "acme-south" }),
                    admitted
                )
                .Value
        );

        foreach (string organization in new[] { DemoOrganizations.Alpha, "ACME-SOUTH", "" })
        {
            var refused = Assert.Throws<InvalidOperationException>(() =>
                AdmittedOrganizationsConfiguration.SelectOrganization(
                    Configuration(new() { ["Organization"] = organization }),
                    admitted
                )
            );
            Assert.Equal("Select an Organization from AdmittedOrganizations.", refused.Message);
        }
    }

    [Fact]
    public async Task ReplyProcessingServesAConfiguredOrganizationAndRefusesAnUnadmittedOne()
    {
        // The reply host reads the configured set and its Organization as `process-sales-replies`
        // does; the registration only binds connections, so an unused one is enough.
        const string runtime = "Host=127.0.0.1;Port=1;Database=unused;Username=unused";
        var configuration = Configuration(
            new() { ["AdmittedOrganizations:0"] = Configured, ["Organization"] = Configured }
        );
        var admitted = AdmittedOrganizationsConfiguration.Read(configuration);
        var services = new ServiceCollection();
        services.AddSalesReservationReplyProcessing(
            runtime,
            admitted,
            configuration[AdmittedOrganizationsConfiguration.OrganizationSetting]!
        );
        await using (
            var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
            )
        )
        await using (var scope = provider.CreateAsyncScope())
        {
            Assert.Equal(
                new TenantId(Configured),
                scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current.Tenant
            );
        }

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddSalesReservationReplyProcessing(
                runtime,
                admitted,
                DemoOrganizations.Alpha
            )
        );
    }

    [Theory(Timeout = 60_000)]
    [InlineData("broker", "read-order", DemoOrganizations.Alpha)]
    [InlineData("local", "read", DemoOrganizations.Alpha)]
    [InlineData("broker", "read-order", Configured)]
    [InlineData("local", "read", Configured)]
    public async Task OperatorRolesRefuseAnUnadmittedOrganizationBeforeConnecting(
        string transport,
        string role,
        string organization
    )
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        // Both databases point at a listener, so it shows whether startup reached a connection.
        using var database = new ConnectionListener();
        await using var worker = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            new()
            {
                ["Transport"] = transport,
                ["ConnectionStrings__Sales"] = database.Postgres,
                ["ConnectionStrings__Inventory"] = database.Postgres,
                ["AdmittedOrganizations__0"] = Configured,
                ["Organization"] = organization,
            },
            "--role",
            role,
            "--OrderId",
            Guid.NewGuid().ToString("D")
        );
        if (organization == Configured)
        {
            // The paired control: an admitted Organization goes on to check its login.
            await database.WaitForConnectionAsync(token);
            return;
        }

        Assert.NotEqual(0, await worker.WaitForExitAsync(token));
        Assert.False(database.Reached);
    }

    [Fact]
    public void AmbiguousOrDuplicateOrganizationIdsAreRefused()
    {
        string[][] refused =
        [
            [],
            [""],
            [" "],
            [" acme-north"],
            ["acme-north "],
            [Configured, Configured],
        ];
        foreach (string[] organizations in refused)
            Assert.ThrowsAny<ArgumentException>(() => new AdmittedOrganizations(organizations));

        Assert.False(Admitted.Admits(null));
        Assert.False(Admitted.Admits("ACME-NORTH"));
        Assert.True(Admitted.Admits(Configured));
    }

    private static AsyncServiceScope Scope(ServiceProvider provider, string organization)
    {
        var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(organization)));
        scope
            .ServiceProvider.GetRequiredService<IActorContextInitializer>()
            .Initialize(new ActorContext(Actor.System(new ActorId("sales.admission-proof"))));
        return scope;
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static IncomingMessage StockIssueCommand(string organization) =>
        Message(
            Guid.NewGuid(),
            StockIssueMessageAdmission.SalesProducer,
            StockIssueMessageAdmission.Subscription,
            new IssueStockV1(Guid.NewGuid(), 2, 1),
            organization,
            Guid.NewGuid()
        );

    private static IncomingMessage StockIssueReply(string organization)
    {
        Guid id = Guid.NewGuid();
        return Message(
            id,
            StockIssueReplyAdmission.Producer,
            "inventory.stock-issue-recorded",
            new StockIssueRecordedV1(
                id,
                organization,
                Guid.NewGuid(),
                3,
                1,
                4,
                DateTimeOffset.UtcNow
            ),
            organization,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
    }

    private static IncomingMessage ReservationCommand(string organization) =>
        Message(
            Guid.NewGuid(),
            "sales",
            "inventory.reserve-stock",
            new ReserveStockV1(Guid.NewGuid(), Guid.NewGuid(), 2, 1),
            organization,
            Guid.NewGuid()
        );

    private static IncomingMessage ReservationOutcome(string organization) =>
        Message(
            Guid.NewGuid(),
            "inventory",
            "inventory.reservation-decided",
            new StockReservationDecidedV1(
                Guid.NewGuid(),
                Guid.NewGuid(),
                2,
                1,
                StockReservationDecision.Reserved
            ),
            organization,
            Guid.NewGuid(),
            Guid.NewGuid()
        );

    private static IncomingMessage Message<TPayload>(
        Guid id,
        string producer,
        string name,
        TPayload payload,
        string organization,
        Guid correlation,
        Guid? causation = null
    ) =>
        new(
            id,
            producer,
            name,
            1,
            JsonSerializer.SerializeToElement(payload, WireJson),
            organization,
            correlation.ToString("D"),
            causation?.ToString("D")
        );
}
