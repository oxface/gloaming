using System.Reflection;
using System.Xml.Linq;

namespace Gloaming.ArchitectureTests;

// Reads project files in place from the checkout that built this suite.
internal static class RepositoryProjects
{
    private static readonly Lazy<IReadOnlyDictionary<string, ProjectDeclaration>> ShippingPackages =
        new(DiscoverPackages);

    public static string Root { get; } =
        typeof(RepositoryProjects)
            .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "RepositoryRoot")
            .Value
        ?? throw new InvalidOperationException("The suite was built without a repository root.");

    // The same set as PackageSmoke's src/Gloaming.*/Gloaming.*/Gloaming.*.csproj glob.
    public static IReadOnlyDictionary<string, ProjectDeclaration> Packages =>
        ShippingPackages.Value;

    private static readonly string[] SolutionProjectPaths = XDocument
        .Load(Path.Combine(Root, "Gloaming.slnx"))
        .Descendants("Project")
        .Select(project => Path.GetFullPath(Path.Combine(Root, (string)project.Attribute("Path")!)))
        .ToArray();

    // Every project in the solution, by assembly name.
    public static IReadOnlySet<string> SolutionProjects { get; } =
        SolutionProjectPaths
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .ToHashSet(StringComparer.Ordinal);

    // Solution projects that set IsTestProject, by assembly name. The same set as the suite
    // inventory in eng/repository/test-suites.test.ts.
    public static IReadOnlyDictionary<string, string> TestProjects { get; } =
        SolutionProjectPaths
            .Where(path =>
                XDocument
                    .Load(path)
                    .Descendants("IsTestProject")
                    .Any(property => property.Value == "true")
            )
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal);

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

internal sealed record ProjectDeclaration(string Name, string FilePath, XDocument Document)
{
    public static ProjectDeclaration Load(string path)
    {
        string fullPath = Path.GetFullPath(path);
        return new(Path.GetFileNameWithoutExtension(fullPath), fullPath, XDocument.Load(fullPath));
    }

    public string[] ProjectPaths =>
        Items("ProjectReference")
            .Select(include =>
                Path.GetFullPath(Path.Combine(Path.GetDirectoryName(FilePath)!, include))
            )
            .ToArray();

    public string[] Projects =>
        Items("ProjectReference")
            .Select(include => Path.GetFileNameWithoutExtension(include))
            .Order(StringComparer.Ordinal)
            .ToArray();

    public string[] Packages => Items("PackageReference").Order(StringComparer.Ordinal).ToArray();

    public string[] Frameworks =>
        Items("FrameworkReference").Order(StringComparer.Ordinal).ToArray();

    public string[] InternalsVisibleTo =>
        Items("InternalsVisibleTo").Order(StringComparer.Ordinal).ToArray();

    // `dotnet add reference` writes backslashes, which Path does not split on Linux.
    private IEnumerable<string> Items(string type) =>
        Document
            .Descendants(type)
            .Select(item => ((string)item.Attribute("Include")!).Replace('\\', '/'));
}
