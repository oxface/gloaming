using System.Reflection;
using System.Xml.Linq;

namespace Gloaming.ArchitectureTests;

// Reads project files in place from the checkout that built this suite.
internal static class RepositoryProjects
{
    private static readonly Lazy<IReadOnlyDictionary<string, ProjectDeclaration>> ShippingPackages =
        new(DiscoverPackages);

    private static readonly string[] TestSuffixes = [".Tests", ".IntegrationTests", ".SystemTests"];

    public static string Root { get; } =
        typeof(RepositoryProjects)
            .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "RepositoryRoot")
            .Value
        ?? throw new InvalidOperationException("The suite was built without a repository root.");

    // The same set as PackageSmoke's src/Gloaming.*/Gloaming.*/Gloaming.*.csproj glob.
    public static IReadOnlyDictionary<string, ProjectDeclaration> Packages =>
        ShippingPackages.Value;

    public static readonly string[] SolutionProjectPaths = XDocument
        .Load(Path.Combine(Root, "Gloaming.slnx"))
        .Descendants("Project")
        .Select(project => Path.GetFullPath(Path.Combine(Root, (string)project.Attribute("Path")!)))
        .ToArray();

    // Every project in the solution, by assembly name.
    public static IReadOnlySet<string> SolutionProjects { get; } =
        SolutionProjectPaths
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .ToHashSet(StringComparer.Ordinal);

    // Solution projects whose name makes them test projects (Directory.Build.props), by assembly
    // name.
    public static IReadOnlyDictionary<string, string> TestProjects { get; } =
        SolutionProjectPaths
            .Where(IsTestProject)
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal);

    public static bool IsTestProject(string path) =>
        TestSuffixes.Any(suffix =>
            Path.GetFileNameWithoutExtension(path).EndsWith(suffix, StringComparison.Ordinal)
        );

    public static ProjectDeclaration Load(string relativePath) =>
        ProjectDeclaration.Load(Path.Combine(Root, relativePath));

    // A family is the src/Gloaming.<Family>/ directory that groups its packages and their tests.
    public static string Family(string package) => Path.GetFileName(FamilyDirectory(package));

    public static string FamilyDirectory(string package) =>
        Path.GetDirectoryName(Path.GetDirectoryName(Packages[package].FilePath))!;

    // The package and every shipping package it declares directly or transitively. Other
    // project references are rejected separately, so they are left out here.
    public static IReadOnlySet<string> Closure(string package)
    {
        var closure = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([package]);
        while (pending.TryPop(out string? current))
        {
            if (!Packages.TryGetValue(current, out var declaration) || !closure.Add(current))
                continue;

            foreach (string dependency in declaration.Projects)
                pending.Push(dependency);
        }

        return closure;
    }

    private static Dictionary<string, ProjectDeclaration> DiscoverPackages() =>
        Directory
            .GetDirectories(Path.Combine(Root, "src"), "Gloaming.*")
            .SelectMany(family => Directory.GetDirectories(family, "Gloaming.*"))
            .SelectMany(project => Directory.GetFiles(project, "Gloaming.*.csproj"))
            .Select(ProjectDeclaration.Load)
            .ToDictionary(declaration => declaration.Name, StringComparer.Ordinal);
}
