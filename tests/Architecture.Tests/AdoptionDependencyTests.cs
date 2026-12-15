using System.Text.Json;

namespace Gloaming.ArchitectureTests;

// Package declarations are checked by PackageDependencyTests; these consumers show that each
// family can be adopted with only its documented package closure.
public sealed class AdoptionDependencyTests
{
    [Fact]
    public void CodecExampleDeclaresOnlySerializationWithoutHistoryOrInfrastructure() =>
        Check(
            "src/Gloaming.Events/samples/EventCodecDemo/EventCodecDemo.csproj",
            projects: ["Gloaming.Events.Serialization"],
            packages: []
        );

    [Fact]
    public void ContextCompositionUsesOnlyTheTwoIndependentCoresAndNativeDi() =>
        Check(
            "tests/ContextComposition.Tests/ContextComposition.Tests.csproj",
            projects: ["Gloaming.ActorIdentity", "Gloaming.Tenancy"],
            packages: ["Microsoft.Extensions.DependencyInjection", "xunit.v3.mtp-v2"]
        );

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
            "Gloaming.Messaging.EntityFrameworkCore.Hosting/",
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
    public void IndependentStorageConsumerDeclaresOnlyStorageAndNativeProviderPackages() =>
        Check(
            "src/Gloaming.EventSourcing/samples/EventStorageDemo/EventStorageDemo.csproj",
            projects: ["Gloaming.EventSourcing", "Gloaming.EventSourcing.EntityFrameworkCore"],
            packages:
            [
                "Microsoft.EntityFrameworkCore.Design",
                "Npgsql.EntityFrameworkCore.PostgreSQL",
            ]
        );

    private static void Check(string project, string[] projects, string[] packages)
    {
        var declaration = RepositoryProjects.Load(project);
        Assert.Equal(projects.Order(StringComparer.Ordinal), declaration.Projects);
        Assert.Equal(packages.Order(StringComparer.Ordinal), declaration.Packages);
        Assert.Empty(declaration.Frameworks);
    }
}
