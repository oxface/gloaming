using ArchUnitNET.Domain;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.AspNetCore.Http;
using static ArchUnitNET.Fluent.ArchRuleDefinition;
using ReflectionAssembly = System.Reflection.Assembly;

namespace Gloaming.ArchitectureTests;

public sealed class SampleModuleBoundaryTests
{
    private static readonly ReflectionAssembly[] Modules =
    [
        typeof(AccessDbContext).Assembly,
        typeof(InventoryDbContext).Assembly,
        typeof(SalesDbContext).Assembly,
    ];
    private static readonly ReflectionAssembly[] Contracts =
    [
        typeof(IApplicationAccess).Assembly,
        typeof(IStockCatalog).Assembly,
        typeof(ICustomerProfiles).Assembly,
    ];

    private static readonly ReflectionAssembly EntityFramework =
        typeof(Microsoft.EntityFrameworkCore.DbContext).Assembly;

    // Every shipping package, so a new package is checked without editing this list.
    private static readonly ReflectionAssembly[] Libraries = RepositoryProjects
        .Packages.Keys.Order(StringComparer.Ordinal)
        .Select(package => ReflectionAssembly.Load(package))
        .ToArray();
    private static readonly Architecture Architecture = new ArchLoader()
        .LoadAssemblies([
            .. Modules,
            .. Contracts,
            .. Libraries,
            typeof(Samples.Wholesale.Worker.Broker.WorkflowComposition).Assembly,
            typeof(DemoComposition).Assembly,
            EntityFramework,
            typeof(HttpContext).Assembly,
            typeof(Gloaming.Messaging.RabbitMQ.RabbitMqSession).Assembly,
            typeof(RabbitMQ.Client.IConnection).Assembly,
        ])
        .Build();

    [Theory]
    [InlineData("Access", "Sales")]
    [InlineData("Sales", "Access")]
    [InlineData("Inventory", "Sales")]
    [InlineData("Sales", "Inventory")]
    [InlineData("Access", "Inventory")]
    [InlineData("Inventory", "Access")]
    public void ModuleImplementations_BetweenPeers_DoNotDependOnEachOther(
        string module,
        string forbidden
    ) => NoDependency(ReflectionAssembly.Load(module), ReflectionAssembly.Load(forbidden));

    [Theory]
    [InlineData("Access.Contracts")]
    [InlineData("Inventory.Contracts")]
    [InlineData("Sales.Contracts")]
    public void ModuleContracts_InWholesale_DependOnNoDbContextHttpContextRabbitMqGloamingOrImplementation(
        string contract
    )
    {
        foreach (
            ReflectionAssembly forbidden in new[]
            {
                EntityFramework,
                typeof(HttpContext).Assembly,
                typeof(Gloaming.Messaging.RabbitMQ.RabbitMqSession).Assembly,
                typeof(RabbitMQ.Client.IConnection).Assembly,
            }
                .Concat(Libraries)
                .Concat(Modules)
        )
            NoDependency(ReflectionAssembly.Load(contract), forbidden);
    }

    // Module project files are not pinned, so check that the broker stays in the hosts.
    [Fact]
    public void ModuleImplementations_InWholesale_DoNotDependOnRabbitMq()
    {
        foreach (ReflectionAssembly module in Modules)
        foreach (
            ReflectionAssembly broker in new[]
            {
                typeof(Gloaming.Messaging.RabbitMQ.RabbitMqSession).Assembly,
                typeof(RabbitMQ.Client.IConnection).Assembly,
            }
        )
            NoDependency(module, broker);
    }

    // Access and Sales store state; only Inventory selects event sourcing.
    [Theory]
    [InlineData("Access")]
    [InlineData("Access.Contracts")]
    [InlineData("Sales")]
    [InlineData("Sales.Contracts")]
    public void StateStoredModulesAndContracts_InWholesale_DependOnNoEventSourcingPackage(
        string module
    )
    {
        var eventSourcing = Libraries
            .Where(library =>
                library
                    .GetName()
                    .Name!.StartsWith("Gloaming.EventSourcing", StringComparison.Ordinal)
            )
            .ToArray();
        Assert.NotEmpty(eventSourcing);
        foreach (ReflectionAssembly forbidden in eventSourcing)
            NoDependency(ReflectionAssembly.Load(module), forbidden);
    }

    // Library packages cannot reference a sample at all (PackageDependencyTests).
    [Fact]
    public void ModulesAndContracts_InWholesale_DoNotDependOnTheApiOrWorkerHost()
    {
        ReflectionAssembly[] hosts =
        [
            typeof(Samples.Wholesale.Worker.Broker.WorkflowComposition).Assembly,
            typeof(DemoComposition).Assembly,
        ];
        foreach (var host in hosts)
        foreach (var source in Modules.Concat(Contracts))
            NoDependency(source, host);
    }

    [Fact]
    public void BusinessEndpoints_InTheApiHost_DependOnNoModuleImplementation()
    {
        var endpoints = Types()
            .That()
            .ResideInNamespace("Gloaming.Samples.Wholesale.Api.Endpoints");
        Assert.NotEmpty(endpoints.GetObjects(Architecture));
        foreach (ReflectionAssembly forbidden in Modules)
            endpoints
                .Should()
                .NotDependOnAny(Types().That().ResideInAssembly(forbidden))
                .Check(Architecture);
    }

    [Fact]
    public void LocalDeliveryRelays_InTheWorkerHost_DependOnNoModuleImplementationDbContextOrRabbitMq()
    {
        var relays = Types()
            .That()
            .ResideInNamespace("Gloaming.Samples.Wholesale.Worker.Local.Delivery");
        Assert.NotEmpty(relays.GetObjects(Architecture));
        foreach (ReflectionAssembly forbidden in Modules.Append(EntityFramework))
            relays
                .Should()
                .NotDependOnAny(Types().That().ResideInAssembly(forbidden))
                .Check(Architecture);

        foreach (
            ReflectionAssembly broker in new[]
            {
                typeof(Gloaming.Messaging.RabbitMQ.RabbitMqSession).Assembly,
                typeof(RabbitMQ.Client.IConnection).Assembly,
            }
        )
            relays
                .Should()
                .NotDependOnAny(Types().That().ResideInAssembly(broker))
                .Check(Architecture);
    }

    [Theory]
    [InlineData("Gloaming.Samples.Wholesale.Worker.Local")]
    [InlineData("Gloaming.Samples.Wholesale.Worker.Local.Delivery")]
    public void LocalTransportComponents_InEachLocalNamespace_DoNotDependOnRabbitMq(
        string namespaceName
    )
    {
        var components = Types().That().ResideInNamespace(namespaceName);
        Assert.NotEmpty(components.GetObjects(Architecture));
        foreach (
            var broker in new[]
            {
                typeof(Gloaming.Messaging.RabbitMQ.RabbitMqSession).Assembly,
                typeof(RabbitMQ.Client.IConnection).Assembly,
            }
        )
            components
                .Should()
                .NotDependOnAny(Types().That().ResideInAssembly(broker))
                .Check(Architecture);
    }

    private static void NoDependency(ReflectionAssembly source, ReflectionAssembly forbidden)
    {
        var types = Types().That().ResideInAssembly(source);
        var forbiddenTypes = Types().That().ResideInAssembly(forbidden);
        Assert.NotEmpty(types.GetObjects(Architecture));
        Assert.NotEmpty(forbiddenTypes.GetObjects(Architecture));
        types.Should().NotDependOnAny(forbiddenTypes).Check(Architecture);
    }
}
