using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gloaming.ArchitectureTests;

// tests/STRATEGY.md#suite-suffixes: a Fast suite shares at most one PostgreSQL container. xUnit
// creates a fixture once per declaration: once per assembly, class or collection definition. Even
// when its type is already the assembly fixture, a class fixture gets its own instance and
// container.
public sealed class FixtureDeclarationTests
{
    [Fact]
    public void Fixture_InAFastSuite_IsDeclaredOnce()
    {
        var declarations = RepositoryProjects
            .SolutionProjectPaths.Where(path =>
                Path.GetFileNameWithoutExtension(path).EndsWith(".Tests", StringComparison.Ordinal)
            )
            .SelectMany(project =>
                RepositorySources
                    .Files(Path.GetDirectoryName(project)!)
                    .SelectMany(file =>
                        Declared(file)
                            .Select(type =>
                                (
                                    Suite: Path.GetFileNameWithoutExtension(project),
                                    Type: type,
                                    File: RepositorySources.Relative(file)
                                )
                            )
                    )
            )
            .ToArray();

        string[] repeated = declarations
            .GroupBy(declaration => (declaration.Suite, declaration.Type))
            .Where(group => group.Count() > 1)
            .Select(group =>
                $"{group.Key.Suite}: {group.Key.Type} is declared {group.Count()} times, in "
                + string.Join(", ", group.Select(x => x.File).Order(StringComparer.Ordinal))
                + ". Each declaration creates an instance; keep one."
            )
            .ToArray();

        Assert.NotEmpty(declarations);
        Assert.True(repeated.Length == 0, string.Join(Environment.NewLine, repeated));
    }

    // The fixture type of each declaration in the file.
    private static IEnumerable<string> Declared(string file)
    {
        CompilationUnitSyntax[] trees = RepositorySources
            .Trees(File.ReadAllText(file), RepositorySources.Relative(file))
            .ToArray();

        var interfaces = trees
            .SelectMany(tree => tree.DescendantNodes().OfType<GenericNameSyntax>())
            .Where(name =>
                name.Identifier.ValueText is "IClassFixture" or "ICollectionFixture"
                && name.TypeArgumentList.Arguments.Count == 1
            )
            .Select(name => name.TypeArgumentList.Arguments[0]);
        var assembly = trees
            .SelectMany(tree => tree.AttributeLists)
            .Where(list => list.Target?.Identifier.ValueText == "assembly")
            .SelectMany(list => list.Attributes)
            .Select(AssemblyFixture)
            .OfType<TypeSyntax>();

        return interfaces
            .Concat(assembly)
            // One declaration can be in several trees.
            .DistinctBy(type => type.SpanStart)
            .Select(type => RepositorySources.LastName(type)?.ToString() ?? type.ToString());
    }

    // T of [assembly: AssemblyFixture(typeof(T))] or [assembly: AssemblyFixture<T>].
    private static TypeSyntax? AssemblyFixture(AttributeSyntax attribute) =>
        RepositorySources.LastName(attribute.Name) switch
        {
            { Identifier.ValueText: "AssemblyFixture" or "AssemblyFixtureAttribute" } name => name
                is GenericNameSyntax generic
                ? generic.TypeArgumentList.Arguments[0]
                : (
                    attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression
                    as TypeOfExpressionSyntax
                )?.Type,
            _ => null,
        };
}
