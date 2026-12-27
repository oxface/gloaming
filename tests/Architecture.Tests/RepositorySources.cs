using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gloaming.ArchitectureTests;

// Reads the C# sources of the checkout that built this suite as syntax trees.
internal static class RepositorySources
{
    // Every C# file under the directory, without build output.
    public static IEnumerable<string> Files(string directory) =>
        Directory
            .EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(file =>
                !Path.GetRelativePath(directory, file)
                    .Split(Path.DirectorySeparatorChar)
                    .Any(folder => folder is "bin" or "obj")
            );

    public static string Relative(string path) =>
        Path.GetRelativePath(RepositoryProjects.Root, path).Replace('\\', '/');

    // One tree for each set of the symbols that the conditions of the source name, so that every
    // branch of an "#if" is code in one of them. A node can therefore be in several trees, at the
    // same position in each.
    public static IEnumerable<CompilationUnitSyntax> Trees(string source, string path)
    {
        var plain = Tree(source, path, []);
        string[] symbols = plain
            .DescendantNodes(descendIntoTrivia: true)
            .OfType<ConditionalDirectiveTriviaSyntax>()
            .SelectMany(directive => directive.Condition.DescendantNodesAndSelf())
            .OfType<IdentifierNameSyntax>()
            .Select(name => name.Identifier.ValueText)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // The first set is the empty one, which is parsed already.
        return Enumerable
            .Range(1, (1 << symbols.Length) - 1)
            .Select(set => Tree(source, path, symbols.Where((_, bit) => (set & (1 << bit)) != 0)))
            .Prepend(plain);
    }

    // The name without its qualifiers, such as "Fact" of "global::Xunit.Fact".
    public static SimpleNameSyntax? LastName(TypeSyntax type) =>
        type switch
        {
            SimpleNameSyntax name => name,
            QualifiedNameSyntax name => name.Right,
            AliasQualifiedNameSyntax name => name.Name,
            _ => null,
        };

    // A parse error fails the test: the tree would hide what the parser could not read.
    private static CompilationUnitSyntax Tree(
        string source,
        string path,
        IEnumerable<string> symbols
    )
    {
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: symbols),
            path
        );
        var error = tree.GetDiagnostics()
            .FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        return error is null
            ? tree.GetCompilationUnitRoot()
            : throw new InvalidDataException($"The C# parser cannot read the source: {error}");
    }
}
