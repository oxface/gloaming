using System.Text.RegularExpressions;

namespace Gloaming.ArchitectureTests;

// The Package IDs and Namespaces rules of docs/conventions/library-design.md and the suite names of
// tests/STRATEGY.md: a project's folder, name and namespaces agree. A package keeps the SDK's
// defaults, so that its name is its package ID and root namespace. A test project's name and folder
// give the root namespace of its sources. The name also selects the suite, among the built projects
// of the solution, so a test project that has no suite name or is not in the solution never runs.
public sealed class ProjectNameTests
{
    private const string Suite = "(Tests|IntegrationTests|SystemTests)";

    private const string TestRunner = "xunit.v3.mtp-v2";

    private static readonly string[] ProjectFolders = ["src", "samples", "tests"];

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
            .SelectMany(Disagreements)
            .ToArray();

        Assert.True(disagreeing.Length == 0, string.Join(Environment.NewLine, disagreeing));
    }

    [Fact]
    public void Namespace_InATestProject_IsUnderTheRootNamespaceOfItsName()
    {
        string[] elsewhere = RepositoryProjects
            .SolutionProjectPaths.Where(RepositoryProjects.IsTestProject)
            // A suite out of its place has no root namespace; the fact above reports it.
            .Where(IsInItsPlace)
            .SelectMany(NamespacesElsewhere)
            .ToArray();

        Assert.True(elsewhere.Length == 0, string.Join(Environment.NewLine, elsewhere));
    }

    // Directory.Build.props references the runner for a project that has a suite's name.
    [Fact]
    public void TestRunner_InAProjectWithoutASuiteName_IsNotReferenced()
    {
        string[] unselected = ProjectPathsOnDisk()
            .Where(path => !RepositoryProjects.IsTestProject(path))
            .Where(ReferencesTestRunner)
            .Select(path =>
                $"{Relative(path)}: takes {TestRunner}, but no suite runs a project of this name. "
                + "Name it *.Tests, *.IntegrationTests or *.SystemTests, or reference only "
                + "xunit.v3.assert or xunit.v3.extensibility.core."
            )
            .ToArray();

        Assert.True(unselected.Length == 0, string.Join(Environment.NewLine, unselected));
    }

    [Fact]
    public void TestProject_OnDisk_IsInTheSolution()
    {
        string[] unbuilt = ProjectPathsOnDisk()
            .Where(RepositoryProjects.IsTestProject)
            .Except(RepositoryProjects.SolutionProjectPaths)
            .Select(path =>
                $"{Relative(path)}: not in Gloaming.slnx, so it is not built and no suite runs it. "
                + $"Run: dotnet sln Gloaming.slnx add {Relative(path)}"
            )
            .ToArray();

        Assert.True(unbuilt.Length == 0, string.Join(Environment.NewLine, unbuilt));
    }

    private static IEnumerable<string> ProjectPathsOnDisk() =>
        ProjectFolders.SelectMany(folder =>
            Directory.EnumerateFiles(
                Path.Combine(RepositoryProjects.Root, folder),
                "*.csproj",
                SearchOption.AllDirectories
            )
        );

    private static bool ReferencesTestRunner(string path)
    {
        var project = ProjectDeclaration.Load(path);
        return project.Packages.Contains(TestRunner)
            || project
                .Document.Descendants("IsTestProject")
                .Any(element => bool.TryParse(element.Value, out bool value) && value);
    }

    private static string Relative(string path) =>
        Path.GetRelativePath(RepositoryProjects.Root, path).Replace('\\', '/');

    private static bool IsInItsPlace(string path) =>
        Places.Any(place => Regex.IsMatch(Relative(path), place));

    // A test project may state its root namespace, as the one its name gives.
    private static IEnumerable<string> Disagreements(string project)
    {
        if (!IsInItsPlace(project))
            return [$"{Relative(project)}: not in its place"];

        return ProjectDeclaration
            .Load(project)
            .Document.Descendants()
            .Where(element =>
                element.Name.LocalName switch
                {
                    "AssemblyName" or "PackageId" => true,
                    "RootNamespace" => !RepositoryProjects.IsTestProject(project)
                        || element.Value != RootNamespace(project),
                    _ => false,
                }
            )
            .Select(element =>
                $"{Relative(project)}: overrides {element.Name.LocalName} with {element.Value}"
            );
    }

    // Gloaming.<Family>[.<Area>].<Suite> under src/, Gloaming.Samples.<Sample>.<Suite> under
    // samples/ and Gloaming.<Subject>Tests under tests/.
    private static string RootNamespace(string project)
    {
        string name = Path.GetFileNameWithoutExtension(project);
        string[] folders = Relative(project).Split('/');
        return folders[0] switch
        {
            "src" => "Gloaming."
                + Regex.Replace(name, $@"^{folders[1]["Gloaming.".Length..]}(?=\w)", "$0."),
            "samples" => "Gloaming.Samples." + name,
            _ => "Gloaming." + Regex.Replace(name, @"\.\w*Tests$", "Tests"),
        };
    }

    private static IEnumerable<string> NamespacesElsewhere(string project)
    {
        string root = RootNamespace(project);
        string directory = Path.GetDirectoryName(project)!;
        var sources = Directory
            .EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(file =>
                Path.GetRelativePath(directory, file).Split(Path.DirectorySeparatorChar)[0]
                    is not ("bin" or "obj")
            );

        foreach (string file in sources)
        foreach (
            Match declaration in Regex.Matches(
                File.ReadAllText(file),
                @"^namespace ([\w.]+)",
                RegexOptions.Multiline
            )
        )
        {
            string declared = declaration.Groups[1].Value;
            if (declared != root && !declared.StartsWith(root + ".", StringComparison.Ordinal))
                yield return $"{Relative(file)}: {declared} is outside {root}";
        }
    }
}
