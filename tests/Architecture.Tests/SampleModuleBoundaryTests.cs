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

    // The module map: which other modules a module's projects may reference. A module without a
    // row, Access today, may use none.
    private static readonly (string Module, string Uses)[] ModuleMap =
    [
        ("Inventory", "Access"),
        ("Sales", "Access"),
        ("Sales", "Inventory"),
    ];

    private static readonly ProjectDeclaration[] ModuleProjects = Directory
        .GetFiles(
            Path.Combine(RepositoryProjects.Root, "samples/Wholesale/modules"),
            "*.csproj",
            SearchOption.AllDirectories
        )
        .Select(ProjectDeclaration.Load)
        .ToArray();

    // Declared and compiled references: the compiler drops an unused project reference, and code
    // can use a transitive one that no project file declares. Contracts count like implementations.
    private static readonly (string Module, string Uses)[] ModuleReferences = ModuleProjects
        .SelectMany(project =>
            project
                .Projects.Concat(
                    ReflectionAssembly
                        .Load(project.Name)
                        .GetReferencedAssemblies()
                        .Select(reference => reference.Name!)
                )
                .Where(name => ModuleProjects.Any(module => module.Name == name))
                .Select(name => (Module: project.Name.Split('.')[0], Uses: name.Split('.')[0]))
        )
        .Where(reference => reference.Module != reference.Uses)
        .Distinct()
        .ToArray();

    private const string EntityFrameworkPrefix = "Microsoft.EntityFrameworkCore";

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
        // Matched by name, so that providers and other EF, HTTP and Npgsql assemblies count too.
        string[] prefixes =
        [
            EntityFrameworkPrefix,
            "Microsoft.AspNetCore",
            "Microsoft.Extensions.Http",
            "Npgsql",
            "System.Net.Http",
        ];
        string[] references = ReflectionAssembly
            .Load(contract)
            .GetReferencedAssemblies()
            .Select(reference => reference.Name!)
            .Where(name =>
                prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
            )
            .ToArray();
        Assert.Empty(references);

        foreach (
            ReflectionAssembly forbidden in new[]
            {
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
    public void HttpIntegration_InTheApiHost_DependsOnNoModuleImplementation()
    {
        var bridges = Types()
            .That()
            .ResideInNamespace("Gloaming.Samples.Wholesale.Api.HttpIntegration");
        Assert.NotEmpty(bridges.GetObjects(Architecture));
        foreach (ReflectionAssembly forbidden in Modules)
            bridges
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
        string[] entityFramework = relays
            .GetObjects(Architecture)
            .SelectMany(relay => relay.Dependencies)
            // ArchUnit gives a full assembly name for a type outside the loaded assemblies.
            .Select(dependency => dependency.Target.Assembly.Name.Split(',')[0])
            .Where(name =>
                name.StartsWith(EntityFrameworkPrefix, StringComparison.Ordinal)
                || name.StartsWith("Npgsql.EntityFrameworkCore", StringComparison.Ordinal)
            )
            .Distinct()
            .ToArray();
        Assert.Empty(entityFramework);
        foreach (ReflectionAssembly forbidden in Modules)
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

    [Fact]
    public void ModuleReferences_InWholesale_StayInsideTheModuleMap() =>
        Assert.Empty(ModuleReferences.Except(ModuleMap));

    [Fact]
    public void ModuleMapEntries_InWholesale_AreEachUsedByAReference() =>
        Assert.Empty(ModuleMap.Except(ModuleReferences));

    // The compiled rules above cannot see an unused project reference.
    [Fact]
    public void ModuleProjectReferences_ToAnotherModule_NameOnlyItsContracts() =>
        Assert.Empty(
            ModuleProjects.SelectMany(project =>
                project
                    .Projects.Intersect(ModuleProjects.Select(other => other.Name))
                    .Where(name =>
                        !name.EndsWith(".Contracts", StringComparison.Ordinal)
                        && name.Split('.')[0] != project.Name.Split('.')[0]
                    )
                    .Select(name => (project.Name, name))
            )
        );

    [Fact]
    public void ModuleDependencies_InWholesale_HaveNoCycle()
    {
        foreach (var graph in new[] { ModuleMap, ModuleReferences })
        {
            var uses = graph.ToLookup(edge => edge.Module, edge => edge.Uses);
            foreach (var module in uses)
            {
                string? cycle = Cycle(uses, module.Key);
                Assert.True(cycle is null, $"Module cycle: {cycle}");
            }
        }
    }

    // The first cycle that the path leads to, as "A -> B -> A", or null.
    private static string? Cycle(ILookup<string, string> uses, params string[] path)
    {
        foreach (string next in uses[path[^1]])
        {
            int start = Array.IndexOf(path, next);
            string? cycle =
                start < 0
                    ? Cycle(uses, [.. path, next])
                    : string.Join(" -> ", [.. path[start..], next]);
            if (cycle is not null)
                return cycle;
        }
        return null;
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
