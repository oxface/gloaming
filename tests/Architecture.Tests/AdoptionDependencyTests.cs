using System.Text.Json;

namespace Gloaming.ArchitectureTests;

// Package declarations are checked by PackageDependencyTests; these consumers show that each
// family can be adopted with only its documented package closure.
public sealed class AdoptionDependencyTests
{
    [Fact]
    public void DeliveryModules_InTheirProjectFiles_DeclareExactlyTheListedDependencies()
    {
        Check(
            "src/Gloaming.Messaging/samples/Delivery/Exports/Messaging.Exports.csproj",
            projects: ["Gloaming.Messaging.Postgres"],
            packages:
            [
                "Microsoft.EntityFrameworkCore.Design",
                "Npgsql.EntityFrameworkCore.PostgreSQL",
            ]
        );
        Check(
            "src/Gloaming.Messaging/samples/Delivery/Rendering/Messaging.Rendering.csproj",
            projects:
            [
                "Gloaming.Events.Serialization",
                "Gloaming.Messaging.EntityFrameworkCore",
                "Gloaming.Messaging.Postgres",
            ],
            packages:
            [
                "Microsoft.EntityFrameworkCore.Design",
                "Npgsql.EntityFrameworkCore.PostgreSQL",
            ]
        );

        // Only the receiving sample opts into historical payload decoding; Messaging stays codec-free.
        Assert.Contains(
            typeof(Samples.Messaging.Rendering.RenderDbContext).Assembly.GetReferencedAssemblies(),
            reference => reference.Name == "Gloaming.Events.Serialization"
        );
    }

    // Modules register their handlers and failure policies through Gloaming.Messaging; only the
    // hosts that run a worker reference the worker package.
    [Fact]
    public void WholesaleAndDeliveryModules_InTheirProjectFiles_DoNotReferenceTheWorkerPackage()
    {
        string[] modules =
        [
            "samples/Wholesale/modules/Access/Access/Access.csproj",
            "samples/Wholesale/modules/Inventory/Inventory/Inventory.csproj",
            "samples/Wholesale/modules/Sales/Sales/Sales.csproj",
            "src/Gloaming.Messaging/samples/Delivery/Exports/Messaging.Exports.csproj",
            "src/Gloaming.Messaging/samples/Delivery/Rendering/Messaging.Rendering.csproj",
        ];
        string[] workerHosting = modules
            .Where(module =>
                RepositoryProjects.Load(module).Projects.Contains("Gloaming.Messaging.Hosting")
            )
            .Select(module => Path.GetFileName(module))
            .ToArray();
        Assert.Empty(workerHosting);
    }

    // The producer's project file is not pinned, so check its complete runtime graph: an indirect
    // module dependency previously pulled the optional worker package into this API-only host.
    [Fact]
    public void ProducerRuntimeGraph_OfTheDeliverySample_HasNoWorkerHostingRenderingOrRabbitMq()
    {
        string[] forbidden =
        [
            "Gloaming.Messaging.Hosting/",
            "Gloaming.Messaging.RabbitMQ/",
            "Confluent.Kafka/",
            "Messaging.Rendering/",
            "Messaging.Worker/",
            "RabbitMQ.Client/",
        ];
        using var dependencies = JsonDocument.Parse(
            File.ReadAllText(
                Path.ChangeExtension(
                    typeof(Samples.Messaging.Producer.ProducerAssemblyMarker).Assembly.Location,
                    ".deps.json"
                )
            )
        );
        var libraries = dependencies.RootElement.GetProperty("libraries").EnumerateObject();
        Assert.Contains(libraries, library =>
            library.Name.StartsWith("Messaging.Exports/", StringComparison.Ordinal)
        );
        string[] found = libraries
            .Select(library => library.Name)
            .Where(name =>
                forbidden.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
            )
            .ToArray();
        Assert.Empty(found);
    }

    [Fact]
    public void CounterStorageFixture_InItsProjectFile_DeclaresOnlyTheEventSourcingEfPackage() =>
        Check(
            "src/Gloaming.EventSourcing/tests/Fixtures/CounterStorage/CounterStorage.Proof.csproj",
            projects: ["Gloaming.EventSourcing.EntityFrameworkCore"],
            packages: []
        );

    // The family suites are the executable adopters: beyond test infrastructure, the codec suite
    // uses only Serialization (no History) and the reactions suite only the reactions packages
    // and a dependency-free model. PackageDependencyTests pins those packages' closures.
    [Fact]
    public void EventCodecSuite_InItsProjectFile_DeclaresOnlyEventSerializationAndXunit() =>
        Check(
            "src/Gloaming.Events/tests/EventsSerialization.Tests/EventsSerialization.Tests.csproj",
            projects: ["Gloaming.Events.Serialization"],
            packages: ["xunit.v3.mtp-v2"]
        );

    // The reactions behaviour suite is shared by one suite per database; each derives it only.
    [Fact]
    public void ReactionSuites_InTheirProjectFiles_DeclareOnlyReactionsTheEventModelTestSupportAndXunit()
    {
        Check(
            "src/Gloaming.EventReactions/tests/TestSupport/EventReactions.TestSupport.csproj",
            projects:
            [
                "Gloaming.EventReactions",
                "Gloaming.EventReactions.EntityFrameworkCore",
                "ReactionFacts.Proof",
                "TestSupport.EntityFrameworkCore",
            ],
            packages: ["xunit.v3.assert", "xunit.v3.extensibility.core"]
        );
        Check(
            "src/Gloaming.EventReactions/tests/EventReactions.Tests/EventReactions.Tests.csproj",
            projects: ["EventReactions.TestSupport", "Gloaming.EventReactions"],
            packages: ["xunit.v3.mtp-v2"]
        );
        foreach (
            string suite in new[]
            {
                "src/Gloaming.EventReactions/tests/EventReactionsSqlite.Tests/EventReactionsSqlite.Tests.csproj",
                "src/Gloaming.EventReactions/tests/EventReactionsSqlServer.IntegrationTests/EventReactionsSqlServer.IntegrationTests.csproj",
            }
        )
            Check(suite, projects: ["EventReactions.TestSupport"], packages: ["xunit.v3.mtp-v2"]);

        // The shared provider harness and container fixtures bring no Gloaming family with them.
        Assert.Equal(
            ["TestSupport.PostgreSql", "TestSupport.SqlServer"],
            RepositoryProjects
                .Load("tests/Support/EntityFrameworkCore/TestSupport.EntityFrameworkCore.csproj")
                .Projects
        );
        Assert.Empty(
            RepositoryProjects
                .Load("tests/Support/PostgreSql/TestSupport.PostgreSql.csproj")
                .Projects
        );
        Assert.Empty(
            RepositoryProjects.Load("tests/Support/SqlServer/TestSupport.SqlServer.csproj").Projects
        );
    }

    private static void Check(string project, string[] projects, string[] packages)
    {
        var declaration = RepositoryProjects.Load(project);
        Assert.Equal(projects.Order(StringComparer.Ordinal), declaration.Projects);
        Assert.Equal(packages.Order(StringComparer.Ordinal), declaration.Packages);
        Assert.Empty(declaration.Frameworks);
    }
}
