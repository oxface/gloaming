using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gloaming.ArchitectureTests;

// A helper that two packages need is public in a package that both reference, such as Gloaming.AdoNet.
// A copy of one, as a non-public static class of the same name in a second package, shows here: a fix
// would miss it. Helpers of two packages that do different things have different names.
public sealed class SharedHelperTests
{
    [Fact]
    public void NonPublicStaticClass_OfOneName_IsDeclaredInOnePackage()
    {
        var helpers = RepositoryProjects
            .Packages.Values.SelectMany(package =>
                RepositorySources
                    .Files(Path.GetDirectoryName(package.FilePath)!)
                    .SelectMany(file =>
                        Helpers(file).Select(name => (package.FilePath, Name: name, File: file))
                    )
            )
            .GroupBy(helper => helper.Name, StringComparer.Ordinal)
            .ToArray();

        string[] problems = helpers
            .Where(helper => helper.Select(copy => copy.FilePath).Distinct().Count() > 1)
            .SelectMany(helper =>
                helper.Select(copy => $"{copy.Name}: {RepositorySources.Relative(copy.File)}")
            )
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(helpers);
        Assert.True(
            problems.Length == 0,
            "More than one package declares these helpers:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, problems)
        );
    }

    // The static classes of the file that are not public, without the ones inside another type.
    private static IEnumerable<string> Helpers(string file) =>
        RepositorySources
            .Trees(File.ReadAllText(file), file)
            .SelectMany(tree =>
                tree.DescendantNodes(node =>
                    node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax
                )
            )
            .OfType<ClassDeclarationSyntax>()
            .Where(type =>
                type.Modifiers.Any(SyntaxKind.StaticKeyword)
                && !type.Modifiers.Any(SyntaxKind.PublicKeyword)
            )
            .Select(type => type.Identifier.ValueText);
}
