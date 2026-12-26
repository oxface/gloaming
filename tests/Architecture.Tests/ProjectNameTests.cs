using System.Text.RegularExpressions;

namespace Gloaming.ArchitectureTests;

// The Package IDs and Namespaces rules of docs/conventions/library-design.md and the suite names of
// tests/STRATEGY.md: a project's folder, name and root namespace agree. A package keeps the SDK's
// defaults, so that its name is its package ID and root namespace. The build derives a test
// project's root namespace from its name and folder (Directory.Build.props).
public sealed class ProjectNameTests
{
    private const string Suite = "(Tests|IntegrationTests|SystemTests)";

    private static readonly string[] NameOverrides = ["AssemblyName", "PackageId", "RootNamespace"];

    private static readonly string[] Places =
    [
        // A package under its family's folder.
        @"^src/(?<family>Gloaming\.\w+)/(?<name>\k<family>(\.\w+)*)/\k<name>\.csproj$",
        // A family's suite: <Family>[Area].<Suite>.
        $@"^src/Gloaming\.(?<family>\w+)/tests/(?<name>\k<family>([A-Z]\w*)?\.{Suite})/\k<name>\.csproj$",
        // A sample's suite, and a suite that crosses families.
        $@"^samples/(?<sample>\w+)/(?<suite>{Suite})/\k<sample>\.\k<suite>\.csproj$",
        $@"^tests/(?<name>\w+\.{Suite})/\k<name>\.csproj$",
    ];

    [Fact]
    public void ProjectName_OfAPackageOrTestProject_AgreesWithItsFolderAndNamespace()
    {
        string[] disagreeing = RepositoryProjects
            .SolutionProjectPaths.Where(path =>
                RepositoryProjects.IsTestProject(path)
                || Path.GetFileName(path).StartsWith("Gloaming.", StringComparison.Ordinal)
            )
            .Where(path => !IsInItsPlace(path) || OverridesAName(path))
            .Select(path => Path.GetRelativePath(RepositoryProjects.Root, path))
            .ToArray();

        Assert.Empty(disagreeing);
    }

    private static bool IsInItsPlace(string path)
    {
        string relative = Path.GetRelativePath(RepositoryProjects.Root, path).Replace('\\', '/');
        return Places.Any(place => Regex.IsMatch(relative, place));
    }

    private static bool OverridesAName(string path) =>
        ProjectDeclaration
            .Load(path)
            .Document.Descendants()
            .Any(element => NameOverrides.Contains(element.Name.LocalName));
}
