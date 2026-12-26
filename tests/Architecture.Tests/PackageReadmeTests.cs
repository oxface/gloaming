using System.Text.RegularExpressions;

namespace Gloaming.ArchitectureTests;

// Enforces the Package READMEs rule of docs/conventions/repository.md on the README that each
// shipping package is packed with.
public sealed partial class PackageReadmeTests
{
    private static readonly string[] Sections = ["When to use it", "Install", "Example", "Guides"];

    public static TheoryData<string> Packages =>
        new(RepositoryProjects.Packages.Keys.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Packages))]
    public void Readme_OfEachPackage_HasThePackageShape(string package)
    {
        // As src/Directory.Build.props picks the file to pack: the project's own README, else the
        // family's. Either one is titled after its directory, a package ID or a family.
        string readme = Path.Combine(
            Path.GetDirectoryName(RepositoryProjects.Packages[package].FilePath)!,
            "README.md"
        );
        if (!File.Exists(readme))
            readme = Path.Combine(RepositoryProjects.FamilyDirectory(package), "README.md");

        string title = $"# {Path.GetFileName(Path.GetDirectoryName(readme))}";
        string[] lines = LinesOutsideCode(readme)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
        string[] headings = lines
            .Where(line => line.StartsWith("## ", StringComparison.Ordinal))
            .Select(line => line[3..].Trim())
            .ToArray();

        List<string> problems = [];
        if (lines.FirstOrDefault()?.TrimEnd() != title)
            problems.Add($"the first line is not \"{title}\"");

        if (lines.Length < 2 || !SentenceStart().IsMatch(lines[1]))
            problems.Add("the title is not followed by plain text");

        string[] missing = Sections.Except(headings).ToArray();
        problems.AddRange(missing.Select(section => $"the heading \"## {section}\" is missing"));

        if (
            missing.Length == 0
            && (
                !headings.Take(Sections.Length).SequenceEqual(Sections)
                || headings.Skip(Sections.Length).Intersect(Sections).Any()
            )
        )
        {
            problems.Add(
                $"the level-two headings must begin with {string.Join(", ", Sections)}, each once,"
                    + $" but are {string.Join(", ", headings)}"
            );
        }

        Assert.True(
            problems.Count == 0,
            $"{Path.GetRelativePath(RepositoryProjects.Root, readme)}: {string.Join("; ", problems)}."
        );
    }

    // The lines of a Markdown file without the content of its fenced code blocks. An opening fence
    // stays, so that a code block does not pass for a sentence.
    private static IEnumerable<string> LinesOutsideCode(string path)
    {
        string? fence = null;
        foreach (string line in File.ReadLines(path))
        {
            if (fence is null)
            {
                Match opening = Fence().Match(line);
                if (opening.Success)
                    fence = opening.Groups[1].Value;

                yield return line;
            }
            else if (
                line.Trim() is var end
                && end.StartsWith(fence, StringComparison.Ordinal)
                && end.Trim(fence[0]).Length == 0
            )
            {
                fence = null;
            }
        }
    }

    // A word, inline code or a link; not a heading, list, table, quote, image or code block.
    [GeneratedRegex(@"^(\p{L}|`(?!``)|\[(?!!))")]
    private static partial Regex SentenceStart();

    [GeneratedRegex(@"^\s*(`{3,}|~{3,})")]
    private static partial Regex Fence();
}
