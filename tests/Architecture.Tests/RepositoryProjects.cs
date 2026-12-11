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

    // Every project in the solution, by assembly name.
    public static IReadOnlySet<string> SolutionProjects { get; } =
        XDocument
            .Load(Path.Combine(Root, "Gloaming.slnx"))
            .Descendants("Project")
            .Select(project => Path.GetFileNameWithoutExtension((string)project.Attribute("Path")!))
            .ToHashSet(StringComparer.Ordinal);

    public static ProjectDeclaration Load(string relativePath) =>
        ProjectDeclaration.Load(Path.Combine(Root, relativePath));

    // A family is the src/Gloaming.<Family>/ directory that groups its packages.
    public static string Family(string package) =>
        Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(Packages[package].FilePath)))!;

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
    // The ProjectReference metadata that src/Directory.Build.targets packs as an exact range.
    public const string ExactVersion = "GloamingExactVersion";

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

    // Project references that pack records as an exact-version dependency.
    public string[] ExactProjects =>
        Document
            .Descendants("ProjectReference")
            .Where(item => (string?)item.Attribute(ExactVersion) == "true")
            .Select(item => Path.GetFileNameWithoutExtension((string)item.Attribute("Include")!))
            .Order(StringComparer.Ordinal)
            .ToArray();

    public string[] Packages => Items("PackageReference").Order(StringComparer.Ordinal).ToArray();

    public string[] Frameworks =>
        Items("FrameworkReference").Order(StringComparer.Ordinal).ToArray();

    public string[] Friends => Items("InternalsVisibleTo").Order(StringComparer.Ordinal).ToArray();

    private IEnumerable<string> Items(string type) =>
        Document.Descendants(type).Select(item => (string)item.Attribute("Include")!);
}
