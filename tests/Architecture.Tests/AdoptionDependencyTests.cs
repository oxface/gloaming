using System.Text.Json;

namespace Gloaming.ArchitectureTests;

// Package declarations are checked by PackageDependencyTests; these consumers show that each
// family can be adopted with only its documented package closure.
public sealed class AdoptionDependencyTests
{
    [Fact]
    public void MessagingModulesDeclareOnlyUsedContractsAndNativeDependencies()
    {
        Check(
            "src/Gloaming.Messaging/samples/Delivery/Exports/Messaging.Exports.csproj",
            projects: ["Gloaming.Messaging.EntityFrameworkCore.Postgres"],
            packages: ["Microsoft.EntityFrameworkCore.Design"]
        );
        Check(
            "src/Gloaming.Messaging/samples/Delivery/Rendering/Messaging.Rendering.csproj",
            projects:
            [
                "Gloaming.Events.Serialization",
                "Gloaming.Messaging.EntityFrameworkCore.Postgres",
                "Gloaming.Messaging.Hosting",
            ],
            packages: ["Microsoft.EntityFrameworkCore.Design"]
        );

        // Only the receiving sample opts into historical payload decoding; Messaging stays codec-free.
        Assert.Contains(
            typeof(Samples.Messaging.Rendering.RenderDbContext).Assembly.GetReferencedAssemblies(),
            reference => reference.Name == "Gloaming.Events.Serialization"
        );
    }

    // The producer's project file is not pinned, so check its complete runtime graph: an indirect
    // module dependency previously pulled the optional worker package into this API-only host.
    [Fact]
    public void ProducerRuntimeGraphHasNoWorkerHostingRenderingOrBroker()
    {
        string[] forbidden =
        [
            "Gloaming.Messaging.Hosting/",
            "Gloaming.Messaging.RabbitMQ/",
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
        Assert.DoesNotContain(libraries, library =>
            forbidden.Any(prefix => library.Name.StartsWith(prefix, StringComparison.Ordinal))
        );
    }

    [Fact]
    public void IndependentStorageMappingDeclaresOnlyStorageAndNativeProviderPackages() =>
        Check(
            "src/Gloaming.EventSourcing/tests/Fixtures/CounterStorage/CounterStorage.Proof.csproj",
            projects: ["Gloaming.EventSourcing.EntityFrameworkCore"],
            packages: ["Npgsql.EntityFrameworkCore.PostgreSQL"]
        );

    // The family suites are the executable adopters: beyond test infrastructure, the codec suite
    // uses only Serialization (no History) and the reactions suite only the reactions packages
    // and a dependency-free model. PackageDependencyTests pins those packages' closures.
    [Fact]
    public void CodecSuiteAdoptsOnlySerialization() =>
        Check(
            "src/Gloaming.Events/tests/EventsSerialization.Tests/EventsSerialization.Tests.csproj",
            projects: ["Gloaming.Events.Serialization"],
            packages: ["xunit.v3.mtp-v2"]
        );

    [Fact]
    public void ReactionsSuiteAdoptsOnlyReactionsAndADependencyFreeModel()
    {
        Check(
            "src/Gloaming.EventReactions/tests/EventReactions.Tests/EventReactions.Tests.csproj",
            projects:
            [
                "Gloaming.EventReactions",
                "Gloaming.EventReactions.EntityFrameworkCore",
                "ReactionFacts.Proof",
                "TestSupport.PostgreSql",
            ],
            packages:
            [
                "Npgsql.EntityFrameworkCore.PostgreSQL",
                "Testcontainers.PostgreSql",
                "xunit.v3.mtp-v2",
            ]
        );
        // The shared container fixture brings no Gloaming family with it.
        Assert.Empty(
            RepositoryProjects
                .Load("tests/Support/PostgreSql/TestSupport.PostgreSql.csproj")
                .Projects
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
