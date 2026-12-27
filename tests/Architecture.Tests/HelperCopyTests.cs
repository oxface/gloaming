using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gloaming.ArchitectureTests;

// Packages share no source, so a package keeps its own copy of a short driver helper, a non-public
// static class (docs/adr/0049-package-boundaries-without-friend-access.md). A fix that misses a
// copy shows here. Helpers that must differ have different names.
public sealed class HelperCopyTests
{
    [Fact]
    public void HelperCopies_OfOneName_AreTheSameTextApartFromTheNamespace()
    {
        var copies = RepositoryProjects
            .Packages.Values.SelectMany(package =>
                RepositorySources
                    .Files(Path.GetDirectoryName(package.FilePath)!)
                    .SelectMany(file => Helpers(package.FilePath!, file))
            )
            .GroupBy(helper => helper.Name, StringComparer.Ordinal)
            .Where(helper => helper.Select(copy => copy.Package).Distinct().Count() > 1)
            .ToArray();

        string[] problems = copies
            .Where(helper => helper.Select(copy => copy.Text).Distinct().Count() > 1)
            .SelectMany(helper => helper.Select(copy => $"{copy.Name}: {copy.File}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(copies);
        Assert.True(
            problems.Length == 0,
            "The copies of these helpers differ:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, problems)
        );
    }

    // The file's text without its namespace line, for each static class in it that is not public.
    private static IEnumerable<(string Package, string Name, string Text, string File)> Helpers(
        string package,
        string file
    )
    {
        string source = File.ReadAllText(file);
        foreach (var tree in RepositorySources.Trees(source, file))
        {
            var scope = tree.Members.OfType<BaseNamespaceDeclarationSyntax>().SingleOrDefault();
            if (scope is null)
                continue;

            foreach (var type in scope.Members.OfType<ClassDeclarationSyntax>())
                if (
                    type.Modifiers.Any(SyntaxKind.StaticKeyword)
                    && !type.Modifiers.Any(SyntaxKind.PublicKeyword)
                )
                    yield return (
                        package,
                        type.Identifier.ValueText,
                        source.Remove(scope.Name.SpanStart, scope.Name.Span.Length),
                        RepositorySources.Relative(file)
                    );
        }
    }
}
