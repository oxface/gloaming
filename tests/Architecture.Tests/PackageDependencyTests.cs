using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Gloaming.ArchitectureTests;

// Every shipping package needs one reviewed row here. The rules below apply to the discovered
// package set, so a new package fails until its declaration is reviewed.
public sealed class PackageDependencyTests
{
    private const string Ef = "Microsoft.EntityFrameworkCore";
    private const string EfRelational = "Microsoft.EntityFrameworkCore.Relational";
    private const string DiAbstractions = "Microsoft.Extensions.DependencyInjection.Abstractions";
    private const string Logging = "Microsoft.Extensions.Logging.Abstractions";
    private const string NpgsqlEf = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string AspNetCore = "Microsoft.AspNetCore.App";
    private const string Hosting = "Gloaming.Messaging.EntityFrameworkCore.Hosting";

    private static readonly string[] ProjectSections = ["PropertyGroup", "ItemGroup"];
    private static readonly string[] DependencyItems =
    [
        "ProjectReference",
        "PackageReference",
        "FrameworkReference",
        "InternalsVisibleTo",
    ];
    private static readonly string[] IncludeOnly = ["Include"];
    private static readonly string[] IncludeAndExactVersion =
    [
        "Include",
        ProjectDeclaration.ExactVersion,
    ];

    private static readonly Dictionary<string, Dependencies> Expected = new(StringComparer.Ordinal)
    {
        ["Gloaming.ActorIdentity"] = Declares(),
        ["Gloaming.ActorIdentity.AspNetCore"] = Declares(
            projects: ["Gloaming.ActorIdentity"],
            frameworks: [AspNetCore]
        ),
        ["Gloaming.Agents.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore"],
            packages: ["Microsoft.Agents.AI.Abstractions", EfRelational]
        ),
        ["Gloaming.Agents.Workflows"] = Declares(
            packages: ["Microsoft.Agents.AI", "Microsoft.Agents.AI.Workflows"]
        ),
        ["Gloaming.Agents.Workflows.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore"],
            packages: ["Microsoft.Agents.AI", "Microsoft.Agents.AI.Workflows", EfRelational]
        ),
        // Audit Details are admitted with the shared JSON limits (ADR 0045).
        ["Gloaming.Auditing.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.ActorIdentity", "Gloaming.EntityFrameworkCore", "Gloaming.Json"],
            packages: [EfRelational]
        ),
        ["Gloaming.CommandReceipts.EntityFrameworkCore.Postgres"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore"],
            packages: [NpgsqlEf]
        ),
        ["Gloaming.Conversations.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore"],
            packages: [EfRelational]
        ),
        ["Gloaming.EntityFrameworkCore"] = Declares(packages: [Ef, DiAbstractions]),
        ["Gloaming.Evaluations"] = Declares(packages: ["Microsoft.Extensions.AI.Evaluation"]),
        ["Gloaming.EventReactions"] = Declares(),
        ["Gloaming.EventReactions.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore", "Gloaming.EventReactions"],
            packages: [EfRelational, DiAbstractions]
        ),
        ["Gloaming.Events.History"] = Declares(),
        ["Gloaming.Events.Serialization"] = Declares(),
        ["Gloaming.EventSourcing"] = Declares(),
        ["Gloaming.EventSourcing.EntityFrameworkCore"] = Declares(
            projects:
            [
                "Gloaming.EntityFrameworkCore",
                "Gloaming.EventSourcing",
                "Gloaming.Events.History",
                "Gloaming.Json",
            ],
            packages: [EfRelational, DiAbstractions]
        ),
        ["Gloaming.EventSourcing.EntityFrameworkCore.Postgres"] = Declares(
            packages: [NpgsqlEf, DiAbstractions]
        ),
        ["Gloaming.Json"] = Declares(),
        ["Gloaming.Messaging"] = Declares(
            projects: ["Gloaming.Json"],
            friends: ["Gloaming.Messaging.EntityFrameworkCore.Postgres"]
        ),
        ["Gloaming.Messaging.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore", "Gloaming.Messaging"],
            packages: [EfRelational, DiAbstractions]
        ),
        [Hosting] = Declares(
            projects: ["Gloaming.Messaging.EntityFrameworkCore"],
            packages: [Ef, DiAbstractions, "Microsoft.Extensions.Hosting.Abstractions", Logging]
        ),
        // Dispatch and inbox processing record the internal messaging telemetry.
        ["Gloaming.Messaging.EntityFrameworkCore.Postgres"] = Declares(
            projects: ["Gloaming.Messaging", "Gloaming.Messaging.EntityFrameworkCore"],
            packages: [Logging, NpgsqlEf]
        ),
        ["Gloaming.Messaging.RabbitMQ"] = Declares(packages: [Logging, "RabbitMQ.Client"]),
        ["Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres"] = Declares(
            projects: ["Gloaming.Messaging.EntityFrameworkCore.Postgres"],
            packages: ["Cronos"]
        ),
        ["Gloaming.Messaging.Workflows.EntityFrameworkCore"] = Declares(
            projects:
            [
                "Gloaming.EntityFrameworkCore",
                "Gloaming.Messaging",
                "Gloaming.Messaging.EntityFrameworkCore",
            ],
            packages: [EfRelational, DiAbstractions]
        ),
        ["Gloaming.Persistence.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore"],
            packages: [EfRelational],
            friends: ["Gloaming.Persistence.EntityFrameworkCore.Postgres"]
        ),
        // Migration scaffolding derives from the EF provider's annotation provider and migrations
        // SQL generator (ADR 0041).
        ["Gloaming.Persistence.EntityFrameworkCore.Postgres"] = Declares(
            projects: ["Gloaming.Persistence.EntityFrameworkCore", "Gloaming.Tenancy"],
            packages: ["Npgsql", NpgsqlEf]
        ),
        ["Gloaming.Tenancy"] = Declares(),
        ["Gloaming.Tenancy.AspNetCore"] = Declares(
            projects: ["Gloaming.Tenancy"],
            frameworks: [AspNetCore]
        ),
        ["Gloaming.Tenancy.EntityFrameworkCore.Postgres"] = Declares(
            projects: ["Gloaming.Tenancy"],
            packages: [EfRelational, "Npgsql"]
        ),
    };

    public static TheoryData<string> ShippingPackages =>
        new(RepositoryProjects.Packages.Keys.Order(StringComparer.Ordinal).ToArray());

    [Fact]
    public void EveryShippingPackageHasOneReviewedDeclaration()
    {
        Assert.Contains("Gloaming.Json", RepositoryProjects.Packages.Keys);
        Assert.Equal(
            Expected.Keys.Order(StringComparer.Ordinal),
            RepositoryProjects.Packages.Keys.Order(StringComparer.Ordinal)
        );
    }

    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void PackageDeclaresOnlyItsReviewedDependencies(string package)
    {
        Assert.True(
            Expected.TryGetValue(package, out var expected),
            $"Add a reviewed dependency row for {package}."
        );

        var declaration = RepositoryProjects.Packages[package];
        Assert.Equal(expected.Projects.Order(StringComparer.Ordinal), declaration.Projects);
        Assert.Equal(expected.Packages.Order(StringComparer.Ordinal), declaration.Packages);
        Assert.Equal(expected.Frameworks.Order(StringComparer.Ordinal), declaration.Frameworks);
        Assert.Equal(expected.Friends.Order(StringComparer.Ordinal), declaration.Friends);
    }

    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void PackageProjectContainsOnlyPropertiesAndDependencyItems(string package)
    {
        var project = RepositoryProjects.Packages[package].Document.Root!;
        Assert.Equal("Microsoft.NET.Sdk", (string?)project.Attribute("Sdk"));
        // Imports, targets, linked sources and other items would compile or pack content that the
        // reviewed declaration does not show.
        Assert.Empty(
            project
                .Elements()
                .Where(element => !ProjectSections.Contains(element.Name.LocalName))
                .Select(element => element.ToString())
        );
        Assert.Empty(
            project
                .Elements("ItemGroup")
                .Elements()
                .Where(item => !IsReviewedDependencyItem(item))
                .Select(item => item.ToString())
        );
    }

    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void PackageReferencesOnlyOtherShippingPackages(string package)
    {
        var packagePaths = RepositoryProjects
            .Packages.Values.Select(other => other.FilePath)
            .ToHashSet();
        Assert.Empty(
            RepositoryProjects
                .Packages[package]
                .ProjectPaths.Where(path => !packagePaths.Contains(path))
                .Select(path => Path.GetRelativePath(RepositoryProjects.Root, path))
        );
    }

    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void PackageAssemblyUsesOnlyItsDeclaredGloamingClosure(string package)
    {
        var closure = RepositoryProjects.Closure(package);
        Assert.All(
            Compiled(package).GetReferencedAssemblies().Select(reference => reference.Name!),
            reference =>
                Assert.True(
                    !IsRepositoryProject(reference) || closure.Contains(reference),
                    $"{package} references {reference} outside its declared package closure."
                )
        );
    }

    [Fact]
    public void ActorIdentityAndTenancyStayIndependentAndPackageFree()
    {
        foreach (string core in new[] { "Gloaming.ActorIdentity", "Gloaming.Tenancy" })
        {
            var declaration = RepositoryProjects.Packages[core];
            Assert.Empty(declaration.Projects);
            Assert.Empty(declaration.Packages);
            Assert.Empty(declaration.Frameworks);
        }

        foreach (string package in InFamily("Gloaming.ActorIdentity"))
            AssertNoFamilyInClosure(package, "Gloaming.Tenancy");

        foreach (string package in InFamily("Gloaming.Tenancy"))
            AssertNoFamilyInClosure(package, "Gloaming.ActorIdentity");
    }

    [Fact]
    public void PersistenceOwnershipRequiresNeitherContextFamily()
    {
        AssertNoFamilyInClosure(
            "Gloaming.Persistence.EntityFrameworkCore",
            "Gloaming.ActorIdentity"
        );
        AssertNoFamilyInClosure("Gloaming.Persistence.EntityFrameworkCore", "Gloaming.Tenancy");
    }

    [Fact]
    public void EventFamiliesNeedNoMessaging()
    {
        foreach (
            string package in InFamily("Gloaming.Events").Concat(InFamily("Gloaming.EventSourcing"))
        )
            AssertNoFamilyInClosure(package, "Gloaming.Messaging");
    }

    [Fact]
    public void CallableMessagingNeedsNoHostingAbstractions()
    {
        foreach (string package in RepositoryProjects.Packages.Keys.Where(name => name != Hosting))
            Assert.DoesNotContain(Hosting, RepositoryProjects.Closure(package));

        foreach (string package in InFamily("Gloaming.Messaging").Where(name => name != Hosting))
            AssertNoDependencyInClosure(package, "Microsoft.Extensions.Hosting");
    }

    [Fact]
    public void AiDependenciesStayInsideTheAgentAndEvaluationFamilies()
    {
        foreach (string package in RepositoryProjects.Packages.Keys)
        {
            string family = RepositoryProjects.Family(package);
            if (family != "Gloaming.Agents")
                AssertNoDependencyInClosure(package, "Microsoft.Agents");

            if (family is not "Gloaming.Agents" and not "Gloaming.Evaluations")
                AssertNoDependencyInClosure(package, "Microsoft.Extensions.AI");
        }
    }

    [Fact]
    public void EvaluationRunnerNeedsNoEfOrDatabaseProvider()
    {
        foreach (string package in InFamily("Gloaming.Evaluations"))
        {
            AssertNoDependencyInClosure(package, "Microsoft.EntityFrameworkCore");
            AssertNoDependencyInClosure(package, "Npgsql");
        }
    }

    [Fact]
    public void AgentStoresRemainSeparatelySelectable()
    {
        AssertNoDependencyInClosure("Gloaming.Conversations.EntityFrameworkCore", "Npgsql");
        AssertNoDependencyInClosure(
            "Gloaming.Agents.EntityFrameworkCore",
            "Microsoft.Agents.AI.Workflows"
        );
        AssertNoDependencyInClosure(
            "Gloaming.Agents.EntityFrameworkCore",
            "Gloaming.Agents.Workflows"
        );
        AssertNoDependencyInClosure("Gloaming.Agents.Workflows", "Microsoft.EntityFrameworkCore");
        AssertNoDependencyInClosure("Gloaming.Agents.Workflows", "Npgsql");
    }

    [Fact]
    public void FriendAccessIsGrantedOnlyToReviewedDependentPackages()
    {
        var expected = Expected
            .SelectMany(row => row.Value.Friends.Select(friend => $"{row.Key} -> {friend}"))
            .Order(StringComparer.Ordinal);
        var compiled = RepositoryProjects
            .Packages.Keys.SelectMany(package =>
                Compiled(package)
                    .GetCustomAttributes<InternalsVisibleToAttribute>()
                    .Select(attribute =>
                        $"{package} -> {new AssemblyName(attribute.AssemblyName).Name}"
                    )
            )
            .Order(StringComparer.Ordinal);
        Assert.Equal(expected, compiled);
    }

    // A friend sees the internals of the exact grantor assembly it builds against, and every
    // Gloaming assembly keeps AssemblyVersion 1.0.0.0, so the runtime would bind it to another
    // release's grantor without complaint. A direct exact-version dependency makes restore reject
    // that mix, apart from a consumer's direct newer grantor, which NuGet only warns about
    // (NU1608). Other sibling dependencies keep NuGet's ordinary minimum version.
    [Fact]
    public void FriendPackagesDependOnTheirGrantorsExactVersion()
    {
        var pinned = Expected
            .SelectMany(row => row.Value.Friends.Select(friend => $"{friend} -> {row.Key}"))
            .Order(StringComparer.Ordinal);
        var declared = RepositoryProjects
            .Packages.SelectMany(package =>
                package.Value.ExactProjects.Select(grantor => $"{package.Key} -> {grantor}")
            )
            .Order(StringComparer.Ordinal);
        Assert.Equal(pinned, declared);
    }

    private static bool IsReviewedDependencyItem(XElement item)
    {
        // Child metadata elements would change what is packed or referenced without showing in
        // the declaration that the rules above read.
        if (!DependencyItems.Contains(item.Name.LocalName) || item.HasElements)
            return false;

        string[] attributes = item.Attributes()
            .Select(attribute => attribute.Name.LocalName)
            .ToArray();
        if (attributes.SequenceEqual(IncludeOnly))
            return true;

        // A friend's reference to its grantor packs as an exact version.
        return item.Name.LocalName == "ProjectReference"
            && attributes.SequenceEqual(IncludeAndExactVersion)
            && (string?)item.Attribute(ProjectDeclaration.ExactVersion) == "true";
    }

    private static Dependencies Declares(
        string[]? projects = null,
        string[]? packages = null,
        string[]? frameworks = null,
        string[]? friends = null
    ) => new(projects ?? [], packages ?? [], frameworks ?? [], friends ?? []);

    private static string[] InFamily(string family)
    {
        string[] packages = RepositoryProjects
            .Packages.Keys.Where(package => RepositoryProjects.Family(package) == family)
            .ToArray();
        Assert.NotEmpty(packages);
        return packages;
    }

    private static Assembly Compiled(string package)
    {
        try
        {
            return Assembly.Load(new AssemblyName(package));
        }
        catch (FileNotFoundException exception)
        {
            throw new InvalidOperationException(
                $"Reference {package} from Architecture.Tests so its compiled dependencies are checked.",
                exception
            );
        }
    }

    private static bool IsRepositoryProject(string assembly) =>
        RepositoryProjects.Packages.ContainsKey(assembly)
        || RepositoryProjects.SolutionProjects.Contains(assembly);

    private static void AssertNoFamilyInClosure(string package, string forbiddenFamily) =>
        Assert.All(RepositoryProjects.Closure(package), dependency =>
            Assert.True(
                RepositoryProjects.Family(dependency) != forbiddenFamily,
                $"{package} depends on {dependency} from {forbiddenFamily}."
            )
        );

    // Checks the declared third-party packages and compiled references of the package and of
    // every shipping package it depends on.
    private static void AssertNoDependencyInClosure(string package, string forbiddenPrefix)
    {
        foreach (string member in RepositoryProjects.Closure(package))
        {
            var declaration = RepositoryProjects.Packages[member];
            string[] dependencies =
            [
                .. declaration.Packages,
                .. declaration.Frameworks,
                .. Compiled(member).GetReferencedAssemblies().Select(reference => reference.Name!),
            ];
            Assert.All(dependencies, dependency =>
                Assert.False(
                    dependency.StartsWith(forbiddenPrefix, StringComparison.Ordinal),
                    $"{package} depends on {dependency} through {member}."
                )
            );
        }
    }

    private sealed record Dependencies(
        string[] Projects,
        string[] Packages,
        string[] Frameworks,
        string[] Friends
    );
}
