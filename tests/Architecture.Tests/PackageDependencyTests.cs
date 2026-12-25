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
    private const string Logging = "Microsoft.Extensions.Logging.Abstractions";
    private const string DependencyInjection =
        "Microsoft.Extensions.DependencyInjection.Abstractions";
    private const string NpgsqlEf = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string AspNetCore = "Microsoft.AspNetCore.App";
    private const string Hosting = "Gloaming.Messaging.Hosting";

    private const string ActorIdentity = "Gloaming.ActorIdentity";
    private const string Auditing = "Gloaming.Auditing";
    private const string Events = "Gloaming.Events";
    private const string EventSourcing = "Gloaming.EventSourcing";
    private const string Messaging = "Gloaming.Messaging";
    private const string StorageVerification = "Gloaming.StorageVerification";
    private const string Tenancy = "Gloaming.Tenancy";

    private static readonly string[] ProjectSections = ["PropertyGroup", "ItemGroup"];
    private static readonly string[] DependencyItems =
    [
        "ProjectReference",
        "PackageReference",
        "FrameworkReference",
        "InternalsVisibleTo",
    ];
    private static readonly string[] IncludeOnly = ["Include"];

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
        ["Gloaming.Agents.Workflows"] = Declares(packages: ["Microsoft.Agents.AI.Workflows"]),
        ["Gloaming.Agents.Workflows.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore"],
            packages: ["Microsoft.Agents.AI.Workflows", EfRelational]
        ),
        // Audit Details are admitted with the shared JSON limits (ADR 0034).
        ["Gloaming.Auditing.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.ActorIdentity", "Gloaming.EntityFrameworkCore", "Gloaming.Json"],
            packages: [EfRelational]
        ),
        // The receipt stores share the key, result and conflict types and reference no EF
        // (ADR 0050). The SQL Server and SQLite stores use the base ADO.NET types; the caller's
        // connection supplies the driver.
        ["Gloaming.CommandReceipts"] = Declares(),
        // The mappings of the PostgreSQL and SQL Server tables for migrations. The relational API
        // expresses all of both, so they need neither a provider nor a storage package.
        ["Gloaming.CommandReceipts.EntityFrameworkCore.Postgres"] = Declares(
            packages: [EfRelational]
        ),
        ["Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer"] = Declares(
            packages: [EfRelational]
        ),
        // The mapping of the SQLite table, with the shared STRICT call.
        ["Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore.Sqlite"],
            packages: [EfRelational]
        ),
        ["Gloaming.CommandReceipts.Postgres"] = Declares(
            projects: ["Gloaming.CommandReceipts", "Gloaming.StorageVerification.Postgres"],
            packages: ["Npgsql"]
        ),
        ["Gloaming.CommandReceipts.Sqlite"] = Declares(
            projects: ["Gloaming.CommandReceipts", "Gloaming.StorageVerification.Sqlite"]
        ),
        ["Gloaming.CommandReceipts.SqlServer"] = Declares(
            projects: ["Gloaming.CommandReceipts", "Gloaming.StorageVerification.SqlServer"]
        ),
        // Transcript payloads are held to their budget with the shared JSON rule (ADR 0034).
        ["Gloaming.Conversations.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore", "Gloaming.Json"],
            packages: [EfRelational]
        ),
        ["Gloaming.EntityFrameworkCore"] = Declares(packages: [Ef]),
        // The STRICT call that the SQLite mapping packages share. Its SQL generator derives from the
        // provider's. The application chooses the native SQLite library.
        ["Gloaming.EntityFrameworkCore.Sqlite"] = Declares(
            packages: ["Microsoft.EntityFrameworkCore.Sqlite.Core"]
        ),
        ["Gloaming.Evaluations"] = Declares(packages: ["Microsoft.Extensions.AI.Evaluation"]),
        ["Gloaming.EventReactions"] = Declares(),
        ["Gloaming.EventReactions.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore", "Gloaming.EventReactions"],
            packages: [EfRelational]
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
            packages: [EfRelational]
        ),
        // The committed feed per database over the caller's ADO.NET transaction.
        ["Gloaming.EventSourcing.Postgres"] = Declares(
            projects: ["Gloaming.EventSourcing"],
            packages: ["Npgsql"]
        ),
        ["Gloaming.EventSourcing.Sqlite"] = Declares(
            projects: ["Gloaming.EventSourcing"],
            packages: ["Microsoft.Data.Sqlite"]
        ),
        ["Gloaming.Json"] = Declares(),
        ["Gloaming.Messaging"] = Declares(projects: ["Gloaming.Json"]),
        ["Gloaming.Messaging.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore", "Gloaming.Messaging"],
            packages: [EfRelational]
        ),
        // The mapping of the PostgreSQL tables for migrations. The relational API expresses all of
        // it, so it needs neither the Npgsql provider nor the storage package.
        ["Gloaming.Messaging.EntityFrameworkCore.Postgres"] = Declares(
            projects: ["Gloaming.Messaging"],
            packages: [EfRelational]
        ),
        // The mapping of the SQLite tables for migrations, with the shared STRICT call.
        ["Gloaming.Messaging.EntityFrameworkCore.Sqlite"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore.Sqlite", "Gloaming.Messaging"],
            packages: [EfRelational]
        ),
        // The mapping of the SQL Server tables. The relational API has no clustered index,
        // nonclustered key or included columns, so it needs the provider.
        ["Gloaming.Messaging.EntityFrameworkCore.SqlServer"] = Declares(
            projects: ["Gloaming.Messaging"],
            packages: ["Microsoft.EntityFrameworkCore.SqlServer"]
        ),
        [Hosting] = Declares(projects: ["Gloaming.Messaging"]),
        // PostgreSQL outbox, inbox, due-intent and contribution storage over the caller's ADO.NET transaction (ADR 0050).
        ["Gloaming.Messaging.Postgres"] = Declares(
            projects: ["Gloaming.Messaging", "Gloaming.StorageVerification.Postgres"],
            packages: ["Npgsql"]
        ),
        // SQLite and SQL Server storage on the base ADO.NET types; the caller's connection supplies
        // the driver.
        ["Gloaming.Messaging.Sqlite"] = Declares(
            projects: ["Gloaming.Messaging", "Gloaming.StorageVerification.Sqlite"]
        ),
        ["Gloaming.Messaging.SqlServer"] = Declares(
            projects: ["Gloaming.Messaging", "Gloaming.StorageVerification.SqlServer"]
        ),
        ["Gloaming.Messaging.Kafka"] = Declares(
            projects: ["Gloaming.Messaging"],
            packages: ["Confluent.Kafka"]
        ),
        ["Gloaming.Messaging.RabbitMQ"] = Declares(
            projects: ["Gloaming.Messaging"],
            packages: ["RabbitMQ.Client"]
        ),
        // The cron calendar. Recurrence itself is in the core and the storage packages, which stay
        // free of Cronos.
        ["Gloaming.Messaging.Cronos"] = Declares(
            projects: ["Gloaming.Messaging"],
            packages: ["Cronos"]
        ),
        // The comparison of live storage with DDL text, for the storage packages of every family. The
        // database packages use the base ADO.NET types; the caller's connection supplies the driver.
        [StorageVerification] = Declares(),
        ["Gloaming.StorageVerification.Postgres"] = Declares(projects: [StorageVerification]),
        ["Gloaming.StorageVerification.Sqlite"] = Declares(projects: [StorageVerification]),
        ["Gloaming.StorageVerification.SqlServer"] = Declares(projects: [StorageVerification]),
        ["Gloaming.Tenancy"] = Declares(),
        ["Gloaming.Tenancy.AspNetCore"] = Declares(
            projects: ["Gloaming.Tenancy"],
            frameworks: [AspNetCore]
        ),
        ["Gloaming.Tenancy.EntityFrameworkCore"] = Declares(
            projects: ["Gloaming.EntityFrameworkCore"],
            packages: [EfRelational]
        ),
        ["Gloaming.Tenancy.EntityFrameworkCore.Postgres"] = Declares(
            projects:
            [
                "Gloaming.Tenancy.EntityFrameworkCore",
                StorageVerification,
                "Gloaming.Tenancy",
            ],
            packages: ["Npgsql", NpgsqlEf]
        ),
    };

    // Boundaries a reviewed row must not cross, so editing a project file and its row together
    // still fails a named intent. Each family's packages keep the listed families out of their
    // closures.
    private static readonly Dictionary<string, string[]> FamilyBoundaries = new(
        StringComparer.Ordinal
    )
    {
        [ActorIdentity] = [Tenancy, Auditing],
        [Auditing] = [Tenancy, Events, EventSourcing, Messaging],
        ["Gloaming.CommandReceipts"] = [ActorIdentity, Tenancy, Messaging],
        [Events] = [ActorIdentity, Tenancy, Auditing, EventSourcing, Messaging],
        [EventSourcing] = [ActorIdentity, Tenancy, Auditing, Messaging],
        [Messaging] = [ActorIdentity, Tenancy, Auditing, Events, EventSourcing],
        // Every storage family can use these packages, so they use none.
        [StorageVerification] =
        [
            ActorIdentity,
            "Gloaming.Agents",
            Auditing,
            "Gloaming.CommandReceipts",
            "Gloaming.Conversations",
            "Gloaming.EntityFrameworkCore",
            "Gloaming.Evaluations",
            "Gloaming.EventReactions",
            Events,
            EventSourcing,
            "Gloaming.Json",
            Messaging,
            Tenancy,
        ],
        [Tenancy] = [ActorIdentity, Auditing],
    };

    // Each package keeps the listed families, packages and third-party prefixes (declared
    // packages and compiled references) out of its closure. Vendor prefixes are listed only where
    // a vendor package excludes another vendor;
    // NeutralPackage_InItsClosure_HasNoListedVendorDependency covers the neutral packages.
    private static readonly Dictionary<string, Boundary> PackageBoundaries = new(
        StringComparer.Ordinal
    )
    {
        // Agent stores remain separately selectable.
        ["Gloaming.Agents.EntityFrameworkCore"] = Excludes(
            packages:
            [
                "Gloaming.Agents.Workflows",
                "Gloaming.Agents.Workflows.EntityFrameworkCore",
            ],
            prefixes: ["Microsoft.Agents.AI.Workflows"]
        ),
        ["Gloaming.Agents.Workflows"] = Excludes(prefixes: [Ef]),
        ["Gloaming.Auditing.EntityFrameworkCore"] = Excludes(
            packages: ["Gloaming.ActorIdentity.AspNetCore"]
        ),
        // The context's own provider supplies the driver, in the version the consumer chose.
        ["Gloaming.CommandReceipts.EntityFrameworkCore.Postgres"] = Excludes(prefixes: ["Npgsql"]),
        ["Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer"] = Excludes(
            prefixes: ["Microsoft.Data.SqlClient", "Microsoft.EntityFrameworkCore.SqlServer"]
        ),
        // Receipt stores take the caller's ADO.NET transaction and serve EF and non-EF callers.
        ["Gloaming.CommandReceipts.Postgres"] = Excludes(prefixes: [Ef]),
        ["Gloaming.CommandReceipts.Sqlite"] = Excludes(prefixes: [Ef, "Microsoft.Data.Sqlite"]),
        ["Gloaming.CommandReceipts.SqlServer"] = Excludes(
            prefixes: [Ef, "Microsoft.Data.SqlClient"]
        ),
        // An application takes it for one mapping package, so it brings no save capability.
        ["Gloaming.EntityFrameworkCore.Sqlite"] = Excludes(
            packages: ["Gloaming.EntityFrameworkCore"]
        ),
        // The evaluation runner needs no EF.
        ["Gloaming.Evaluations"] = Excludes(prefixes: [Ef]),
        ["Gloaming.Events.History"] = Excludes(packages: ["Gloaming.Events.Serialization"]),
        ["Gloaming.Events.Serialization"] = Excludes(packages: ["Gloaming.Events.History"]),
        // The aggregate core needs no event history or EF. Its committed feed contract carries the
        // canonical envelope as System.Text.Json values, so the shared framework's JSON is allowed.
        ["Gloaming.EventSourcing"] = Excludes(families: [Events], prefixes: [Ef]),
        // Event storage uses history integrity, not the payload codec.
        ["Gloaming.EventSourcing.EntityFrameworkCore"] = Excludes(
            packages: ["Gloaming.Events.Serialization"]
        ),
        // The storage-neutral contracts and the workers name no EF package, so a store without
        // EF can implement them (ADR 0050).
        // The feed packages serve EF and non-EF callers; EF projection turns are the EF package's.
        ["Gloaming.EventSourcing.Postgres"] = Excludes(prefixes: [Ef]),
        ["Gloaming.EventSourcing.Sqlite"] = Excludes(prefixes: [Ef, "Npgsql"]),
        [Messaging] = Excludes(prefixes: [Ef]),
        [Hosting] = Excludes(prefixes: [Ef]),
        // The context's own provider supplies Npgsql, in the version the consumer chose.
        ["Gloaming.Messaging.EntityFrameworkCore.Postgres"] = Excludes(prefixes: ["Npgsql"]),
        // The ADO.NET storage names no EF package (ADR 0050).
        ["Gloaming.Messaging.Postgres"] = Excludes(prefixes: [Ef, "RabbitMQ"]),
        ["Gloaming.Messaging.Sqlite"] = Excludes(
            prefixes: [Ef, "Microsoft.Data.Sqlite", "Npgsql", "RabbitMQ"]
        ),
        ["Gloaming.Messaging.SqlServer"] = Excludes(
            prefixes: [Ef, "Microsoft.Data.SqlClient", "Npgsql", "RabbitMQ"]
        ),
        // Storage without EF uses them, and the caller's connection supplies the driver.
        ["Gloaming.StorageVerification.Postgres"] = Excludes(prefixes: [Ef, "Npgsql"]),
        ["Gloaming.StorageVerification.Sqlite"] = Excludes(prefixes: [Ef, "Microsoft.Data.Sqlite"]),
        ["Gloaming.StorageVerification.SqlServer"] = Excludes(
            prefixes: [Ef, "Microsoft.Data.SqlClient"]
        ),
        // HTTP admission needs no EF ownership.
        ["Gloaming.Tenancy.AspNetCore"] = Excludes(
            packages: ["Gloaming.Tenancy.EntityFrameworkCore"]
        ),
        // Ownership requires neither context core; its PostgreSQL policies need Tenancy core only.
        ["Gloaming.Tenancy.EntityFrameworkCore"] = Excludes(
            families: [ActorIdentity, Auditing],
            packages: [Tenancy, "Gloaming.Tenancy.AspNetCore"]
        ),
        ["Gloaming.Tenancy.EntityFrameworkCore.Postgres"] = Excludes(
            families: [ActorIdentity, Auditing, Messaging],
            packages: ["Gloaming.Tenancy.AspNetCore"]
        ),
    };

    // Packages whose compiled references may name only the .NET runtime (System.*) and the
    // listed assemblies. A declared package can bring others transitively (logging brings the
    // dependency injection abstractions), and a declared Gloaming project would satisfy the
    // closure check, so these leaves are checked against what the compiler referenced.
    private static readonly Dictionary<string, string[]> ReferenceAllowlists = new(
        StringComparer.Ordinal
    )
    {
        // Several library packages share this one, so it stays a runtime-only leaf.
        ["Gloaming.Json"] = [],
        // Domain models record pending events without any infrastructure.
        ["Gloaming.EventReactions"] = [],
        // The three receipt stores share it, so it stays a runtime-only leaf too.
        ["Gloaming.CommandReceipts"] = [],
        // The storage packages of every family share it. It reads what their registration methods
        // recorded back through the shared framework's DI abstractions, and uses nothing else.
        [StorageVerification] = [DependencyInjection],
        // The broker lifecycle and the envelope mapping use no dependency injection or hosting.
        ["Gloaming.Messaging.RabbitMQ"] = [Logging, Messaging, "RabbitMQ.Client"],
        // The envelope mapping needs the client's record type and nothing else.
        ["Gloaming.Messaging.Kafka"] = [Messaging, "Confluent.Kafka"],
        // The context cores ship one registration method each, on the shared framework's DI
        // abstractions, and nothing else.
        [ActorIdentity] = [DependencyInjection],
        [Tenancy] = [DependencyInjection],
    };

    // Optional packages: no other package depends on them.
    private static readonly string[] OptionalPackages =
    [
        "Gloaming.Auditing.EntityFrameworkCore",
        "Gloaming.CommandReceipts.EntityFrameworkCore.Postgres",
        "Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer",
        "Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite",
        "Gloaming.EventSourcing.Postgres",
        "Gloaming.EventSourcing.Sqlite",
        "Gloaming.Messaging.Cronos",
        "Gloaming.Messaging.EntityFrameworkCore.Postgres",
        "Gloaming.Messaging.EntityFrameworkCore.Sqlite",
        "Gloaming.Messaging.EntityFrameworkCore.SqlServer",
        Hosting,
        "Gloaming.Messaging.Kafka",
        "Gloaming.Messaging.Postgres",
        "Gloaming.Messaging.RabbitMQ",
        "Gloaming.Messaging.Sqlite",
        "Gloaming.Messaging.SqlServer",
        "Gloaming.Tenancy.EntityFrameworkCore.Postgres",
    ];

    // A database's or broker's code lives in a package named for it; every other package is neutral,
    // the cron calendar's included, because a cron library is neither.
    internal static readonly string[] VendorPackageSuffixes =
    [
        ".Postgres",
        ".SqlServer",
        ".Sqlite",
        ".RabbitMQ",
        ".Kafka",
    ];

    // Database drivers, EF providers and broker clients, by package and assembly name prefix.
    internal static readonly string[] VendorDependencyPrefixes =
    [
        "Npgsql",
        "Microsoft.Data.SqlClient",
        "Microsoft.Data.Sqlite",
        "Microsoft.EntityFrameworkCore.SqlServer",
        "Microsoft.EntityFrameworkCore.Sqlite",
        "RabbitMQ",
        "Confluent",
    ];

    public static TheoryData<string> ShippingPackages =>
        new(RepositoryProjects.Packages.Keys.Order(StringComparer.Ordinal).ToArray());

    public static TheoryData<string> NeutralPackages =>
        new(
            RepositoryProjects
                .Packages.Keys.Where(package =>
                    !VendorPackageSuffixes.Any(suffix =>
                        package.EndsWith(suffix, StringComparison.Ordinal)
                    )
                )
                .Order(StringComparer.Ordinal)
                .ToArray()
        );

    public static TheoryData<string> BoundedFamilies =>
        new(FamilyBoundaries.Keys.Order(StringComparer.Ordinal).ToArray());

    public static TheoryData<string> BoundedPackages =>
        new(PackageBoundaries.Keys.Order(StringComparer.Ordinal).ToArray());

    public static TheoryData<string> AllowlistedPackages =>
        new(ReferenceAllowlists.Keys.Order(StringComparer.Ordinal).ToArray());

    public static TheoryData<string> Optional => new(OptionalPackages);

    [Fact]
    public void DependencyTableRows_AgainstTheShippingPackages_MatchOneForOne()
    {
        Assert.Contains("Gloaming.Json", RepositoryProjects.Packages.Keys);
        Assert.Equal(
            Expected.Keys.Order(StringComparer.Ordinal),
            RepositoryProjects.Packages.Keys.Order(StringComparer.Ordinal)
        );
    }

    // The Namespaces and Authoring namespaces rules of docs/conventions/library-design.md. A
    // namespace under the package ID other than *Authoring could be another package's ID.
    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void PublicTypes_InShippingPackage_AreInItsNamespaces(string package)
    {
        string[] elsewhere = Assembly
            .Load(package)
            .GetExportedTypes()
            .Where(type => !IsOwnNamespace(type.Namespace, package))
            .Select(type => type.FullName!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            elsewhere.Length == 0,
            $"{package} has public types outside its own namespace:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, elsewhere)
        );
    }

    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void ShippingPackage_InItsProjectFile_DeclaresExactlyItsReviewedDependencies(
        string package
    )
    {
        Assert.True(
            Expected.TryGetValue(package, out var expected),
            $"Add a reviewed dependency row for {package}."
        );

        var declaration = RepositoryProjects.Packages[package];
        Assert.Equal(expected.Projects.Order(StringComparer.Ordinal), declaration.Projects);
        Assert.Equal(expected.Packages.Order(StringComparer.Ordinal), declaration.Packages);
        Assert.Equal(expected.Frameworks.Order(StringComparer.Ordinal), declaration.Frameworks);
    }

    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void ProjectFile_InShippingPackage_HoldsOnlyPropertiesReferencesAndInternalsGrants(
        string package
    )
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
                .Where(item =>
                    !DependencyItems.Contains(item.Name.LocalName)
                    || !item.Attributes()
                        .Select(attribute => attribute.Name.LocalName)
                        .SequenceEqual(IncludeOnly)
                )
                .Select(item => item.ToString())
        );
    }

    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void ProjectReferences_InShippingPackage_PointOnlyAtShippingPackages(string package)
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
    public void RepositoryAssemblies_ReferencedByAShippingPackage_AreInItsDeclaredClosure(
        string package
    )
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

    [Theory]
    [MemberData(nameof(AllowlistedPackages))]
    public void CompiledReferences_OfAnAllowlistedPackage_NameOnlyTheRuntimeAndItsAllowlist(
        string package
    )
    {
        string[] allowed = ReferenceAllowlists[package];
        string[] unexpected = Compiled(package)
            .GetReferencedAssemblies()
            .Select(reference => reference.Name!)
            .Where(reference =>
                !reference.StartsWith("System.", StringComparison.Ordinal)
                && !allowed.Contains(reference)
            )
            .ToArray();

        Assert.True(
            unexpected.Length == 0,
            $"{package} references {string.Join(", ", unexpected)} outside its allowlist."
        );
    }

    [Fact]
    public void ActorIdentityAndTenancyCores_InTheirProjectFiles_DeclareNoDependencies()
    {
        foreach (string core in new[] { ActorIdentity, Tenancy })
        {
            var declaration = RepositoryProjects.Packages[core];
            Assert.Empty(declaration.Projects);
            Assert.Empty(declaration.Packages);
            Assert.Empty(declaration.Frameworks);
        }
    }

    [Theory]
    [MemberData(nameof(BoundedFamilies))]
    public void PackageClosures_InABoundedFamily_ExcludeItsForbiddenFamilies(string family)
    {
        foreach (string package in InFamily(family))
        foreach (string forbidden in FamilyBoundaries[family])
            AssertNoFamilyInClosure(package, forbidden);
    }

    [Theory]
    [MemberData(nameof(BoundedPackages))]
    public void PackageClosure_OfABoundedPackage_ExcludesItsForbiddenDependencies(string package)
    {
        Assert.Contains(package, RepositoryProjects.Packages.Keys);
        var boundary = PackageBoundaries[package];
        foreach (string family in boundary.Families)
            AssertNoFamilyInClosure(package, family);

        foreach (string forbidden in boundary.Packages)
            AssertNoPackageInClosure(package, forbidden);

        foreach (string prefix in boundary.Prefixes)
            AssertNoDependencyInClosure(package, prefix);
    }

    [Theory]
    [MemberData(nameof(Optional))]
    public void OptionalPackage_InAnyOtherPackage_IsNotADependency(string optional)
    {
        foreach (string package in RepositoryProjects.Packages.Keys.Where(name => name != optional))
            AssertNoPackageInClosure(package, optional);
    }

    // Vendor neutrality as a convention, not a row per package: a package not named for a vendor
    // keeps the listed database drivers, EF providers and broker clients out of its closure, so
    // editing a neutral package's project file together with its reviewed row still fails.
    [Theory]
    [MemberData(nameof(NeutralPackages))]
    public void NeutralPackage_InItsClosure_HasNoListedVendorDependency(string package)
    {
        foreach (string prefix in VendorDependencyPrefixes)
            AssertNoDependencyInClosure(package, prefix);
    }

    [Fact]
    public void MessagingPackages_OtherThanTheWorkerPackage_DoNotDependOnMicrosoftHosting()
    {
        foreach (string package in InFamily(Messaging).Where(name => name != Hosting))
            AssertNoDependencyInClosure(package, "Microsoft.Extensions.Hosting");
    }

    // Dapper is the consumer's choice: the storage takes the caller's ADO.NET transaction, so a
    // Dapper caller needs no Gloaming package for it (ADR 0050). Only the Messaging Dapper sample
    // and its test reference it.
    [Fact]
    public void Dapper_InAnyPackage_IsNotADependency()
    {
        foreach (string package in RepositoryProjects.Packages.Keys)
            AssertNoDependencyInClosure(package, "Dapper");
    }

    [Fact]
    public void MicrosoftAiDependencies_InPackageClosures_StayWithinTheAgentAndEvaluationFamilies()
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

    // Shipped packages grant internal access only to their own test assemblies (ADR 0049): solution
    // test projects in the package's family, identified by project file name. Grants are read from
    // the project file and from the compiled assembly, which also carries source attributes and
    // grants added by imports.
    [Fact]
    public void InternalsVisibleTo_InEveryShippingPackage_NamesOnlyItsFamilysTestAssemblies()
    {
        Grant[] grants = RepositoryProjects
            .Packages.Keys.SelectMany(package =>
                Granted(package).Select(assembly => new Grant(package, assembly))
            )
            .ToArray();

        Grant[] undeclared = grants.Where(grant => !IsOwnTestAssembly(grant)).ToArray();
        Assert.Empty(undeclared);
    }

    private static Dependencies Declares(
        string[]? projects = null,
        string[]? packages = null,
        string[]? frameworks = null
    ) => new(projects ?? [], packages ?? [], frameworks ?? []);

    private static Boundary Excludes(
        string[]? families = null,
        string[]? packages = null,
        string[]? prefixes = null
    ) => new(families ?? [], packages ?? [], prefixes ?? []);

    private static IEnumerable<string> Granted(string package) =>
        RepositoryProjects
            .Packages[package]
            .InternalsVisibleTo.Concat(
                Compiled(package)
                    .GetCustomAttributes<InternalsVisibleToAttribute>()
                    .Select(attribute => new AssemblyName(attribute.AssemblyName).Name!)
            )
            .Distinct(StringComparer.Ordinal);

    private static bool IsOwnTestAssembly(Grant grant)
    {
        string tests = Path.Combine(RepositoryProjects.FamilyDirectory(grant.Package), "tests");
        return RepositoryProjects.TestProjects.TryGetValue(grant.Assembly, out string? project)
            && project.StartsWith(tests + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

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

    private static bool IsOwnNamespace(string? name, string package) =>
        name == package
        || (
            name is not null
            && name.StartsWith(package + ".", StringComparison.Ordinal)
            && name.EndsWith("Authoring", StringComparison.Ordinal)
        );

    private static void AssertNoFamilyInClosure(string package, string forbiddenFamily)
    {
        Assert.NotEmpty(InFamily(forbiddenFamily));
        Assert.All(RepositoryProjects.Closure(package), dependency =>
            Assert.True(
                RepositoryProjects.Family(dependency) != forbiddenFamily,
                $"{package} depends on {dependency} from {forbiddenFamily}."
            )
        );
    }

    private static void AssertNoPackageInClosure(string package, string forbidden)
    {
        Assert.Contains(forbidden, RepositoryProjects.Packages.Keys);
        Assert.False(
            RepositoryProjects.Closure(package).Contains(forbidden),
            $"{package} depends on {forbidden}."
        );
    }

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

    // ADR 0033: stored payloads can name a Gloaming type with its assembly version.
    [Theory]
    [MemberData(nameof(ShippingPackages))]
    public void AssemblyVersion_ShippingPackage_IsTheRetainedIdentity(string package) =>
        Assert.Equal(new Version(1, 0, 0, 0), Compiled(package).GetName().Version);

    private sealed record Dependencies(string[] Projects, string[] Packages, string[] Frameworks);

    private sealed record Boundary(string[] Families, string[] Packages, string[] Prefixes);

    private sealed record Grant(string Package, string Assembly);
}
