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
