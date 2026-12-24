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
{
    // Neither the demonstration Organizations nor this one are compiled into admission.
    private const string Configured = "acme-north";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private static readonly AdmittedOrganizations Admitted = new([Configured]);

    [Fact]
    public void ReservationCommandAndOutcome_ByOrganization_AreAdmittedOnlyForAConfiguredOne()
    {
        var admissions = new (
            string Name,
            Func<string, IncomingMessage> Message,
            Action<IncomingMessage> Validate
        )[]
        {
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
    public async Task WorkflowStart_ByOrganization_IsAcceptedOnlyForAConfiguredOne()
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

        var order = new StartStockReservationOrder(
            Guid.NewGuid(),
            new(Guid.NewGuid(), 2, 1),
            new(Guid.NewGuid(), 2, 1)
        );
        await using (var refused = Scope(provider, DemoOrganizations.Alpha))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                refused
                    .ServiceProvider.GetRequiredService<IStockReservationOrders>()
                    .StartAsync(order, token)
            );
        }

        await using (var admitted = Scope(provider, Configured))
        {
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
    public void ConfiguredOrganizations_FromHostSettings_AreBoundAndAnEmptyListIsRejected()
    {
        var configured = Options(
                new()
                {
                    ["AdmittedOrganizations:0"] = Configured,
                    ["AdmittedOrganizations:1"] = "acme-south",
                }
            )
            .AdmitOrganizations();
        Assert.Equal(
            [Configured, "acme-south"],
            configured.Organizations.Select(organization => organization.Value)
        );
        Assert.True(configured.Admits("acme-south"));
        Assert.False(configured.Admits(DemoOrganizations.Alpha));

        var missing = Assert.Throws<InvalidOperationException>(() =>
            Options([]).AdmitOrganizations()
        );
        Assert.Contains("AdmittedOrganizations", missing.Message);
    }

    [Fact]
    public void OrganizationSetting_OfAnOperatorCommand_SelectsOnlyAnAdmittedOrganization()
    {
        var admitted = new AdmittedOrganizations([Configured, "acme-south"]);
        Assert.Equal(Configured, Options([]).SelectOrganization(admitted).Value);
        Assert.Equal(
            "acme-south",
            Options(new() { ["Organization"] = "acme-south" }).SelectOrganization(admitted).Value
        );

        foreach (string organization in new[] { DemoOrganizations.Alpha, "ACME-SOUTH", "" })
        {
            var refused = Assert.Throws<InvalidOperationException>(() =>
                Options(new() { ["Organization"] = organization }).SelectOrganization(admitted)
            );
            // The setting to correct, not only the AdmittedOrganizations it is chosen from.
            Assert.Matches(@"\bOrganization\b", refused.Message);
        }
    }

    [Theory(Timeout = 60_000)]
    [InlineData("broker", "read-order", DemoOrganizations.Alpha)]
    [InlineData("local", "read", DemoOrganizations.Alpha)]
    [InlineData("broker", "read-order", Configured)]
    [InlineData("local", "read", Configured)]
    public async Task OperatorReadRole_OnStartup_ConnectsOnlyForAnAdmittedOrganization(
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
    public void OrganizationIds_MissingBlankPaddedOrRepeated_AreRejected()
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

    private static WorkerOptions Options(Dictionary<string, string?> values) =>
        WorkerOptions.Bind(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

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
