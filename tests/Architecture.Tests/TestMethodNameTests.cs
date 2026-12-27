using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gloaming.ArchitectureTests;

// The Test method names rule of tests/README.md, on every C# source under src/, samples/ and
// tests/. The sources are read as syntax, without their references, so these tests stay unseen:
// - its attribute comes from a package and derives from FactAttribute under another name;
// - its attribute is renamed by an alias that MSBuild declares, with <Using Alias="…">.
public sealed class TestMethodNameTests
{
    // Three blocks, each an ASCII capital and then ASCII letters and digits.
    private const string Name = @"^[A-Z][A-Za-z0-9]*_[A-Z][A-Za-z0-9]*_[A-Z][A-Za-z0-9]*\z";

    private static readonly string[] SourceFolders = ["src", "samples", "tests"];

    [Fact]
    public void TestMethod_ThatXunitRuns_IsNamedInThreeBlocks()
    {
        var sources = SourceFolders
            .SelectMany(folder =>
                RepositorySources.Files(Path.Combine(RepositoryProjects.Root, folder))
            )
            .Select(file => Read(File.ReadAllText(file), RepositorySources.Relative(file)))
            .ToArray();

        string[] problems = sources
            .SelectMany(source => source.Problems)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(sources.SelectMany(source => source.Tests));
        Assert.True(
            problems.Length == 0,
            "See \"Test method names\" in tests/README.md:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, problems)
        );
    }

    [Fact]
    public void Reader_OfEverySpellingOfATest_SeesTheMethodAndRefusesAHiddenAttribute()
    {
        const string source = """
            using Hidden = Xunit.FactAttribute;
            using NamedFactAttribute = Xunit.FactAttribute;

            class Outer
            {
                [InlineData(1), Theory] void AfterAnotherAttribute() { }
                [method: Fact] void WithATarget() { }
                [global::Xunit.Fact] void Qualified() { }
                [RetryFact<int>] void Generic() { }
                [LinuxFactAttribute] void WithTheFullName() { }
                class Inner { [Fact] void Nested() { } }

                [Fact]
            #if WINDOWS
                void InTheIfBranch() { }
            #else
                void InTheElseBranch() { }
            #endif

                string Text = "[Fact] void InAString() { }";
            }

            class Retry : global::Xunit.TheoryAttribute { }
            sealed class RetryFactAttribute : FactAttribute { }
            """;

        var read = Read(source, "Sample.cs");

        Assert.Equal(
            [
                "Inner.Nested",
                "Outer.AfterAnotherAttribute",
                "Outer.Generic",
                "Outer.InTheElseBranch",
                "Outer.InTheIfBranch",
                "Outer.Qualified",
                "Outer.WithATarget",
                "Outer.WithTheFullName",
            ],
            read.Tests.Order(StringComparer.Ordinal)
        );
        Assert.Equal(["Hidden", "Retry"], read.HiddenAttributes.Order(StringComparer.Ordinal));
    }

    private static Source Read(string source, string path)
    {
        CompilationUnitSyntax[] trees = RepositorySources.Trees(source, path).ToArray();

        var methods = trees
            .SelectMany(tree => tree.DescendantNodes().OfType<AttributeSyntax>())
            // Any name that ends so, such as LinuxFact.
            .Where(attribute => NameEnds(attribute.Name, "(Fact|Theory)(Attribute)?"))
            .Select(attribute => attribute.Parent!.Parent!)
            .Select(node =>
                node switch
                {
                    MethodDeclarationSyntax method => (Node: node, method.Identifier),
                    LocalFunctionStatementSyntax function => (Node: node, function.Identifier),
                    _ => default,
                }
            )
            .Where(method => method.Node is not null)
            // Not by where the method starts: an attribute before an "#if" starts both branches.
            .DistinctBy(method => method.Identifier.SpanStart)
            .Select(method =>
                (
                    Type: method
                        .Node.Ancestors()
                        .OfType<TypeDeclarationSyntax>()
                        .FirstOrDefault()
                        ?.Identifier.ValueText,
                    Method: method.Identifier.ValueText
                )
            )
            .ToArray();

        // A test is known by the name of its attribute, so a class that derives from a test
        // attribute, or an alias of one, keeps the ending.
        var classes = trees
            .SelectMany(tree => tree.DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Where(type => type.BaseList?.Types.Any(parent => IsTestAttribute(parent.Type)) == true)
            .Select(type => type.Identifier);
        var aliases = trees
            .SelectMany(tree => tree.DescendantNodes().OfType<UsingDirectiveSyntax>())
            .Where(import => import.Alias is not null && IsTestAttribute(import.NamespaceOrType))
            .Select(import => import.Alias!.Name.Identifier);
        string[] hidden = classes
            .Concat(aliases)
            .Where(name => !Regex.IsMatch(name.ValueText, @"(Fact|Theory)Attribute\z"))
            .DistinctBy(name => name.SpanStart)
            .Select(name => name.ValueText)
            .ToArray();

        return new(
            methods.Select(method => $"{method.Type}.{method.Method}").ToArray(),
            hidden,
            methods
                .Where(method => !Regex.IsMatch(method.Method, Name))
                .Select(method =>
                    $"{path}: {method.Type}.{method.Method} is not named "
                    + "{Subject}_{Scenario}_{ExpectedResult}"
                )
                .Concat(
                    hidden.Select(name =>
                        $"{path}: {name} names a test attribute; end it in FactAttribute or "
                        + "TheoryAttribute"
                    )
                )
                .ToArray()
        );
    }

    private static bool IsTestAttribute(TypeSyntax type) =>
        NameEnds(type, "(Fact|Theory)Attribute");

    private static bool NameEnds(TypeSyntax type, string pattern) =>
        RepositorySources.LastName(type) is { } name
        && Regex.IsMatch(name.Identifier.ValueText, pattern + @"\z");

    private sealed record Source(string[] Tests, string[] HiddenAttributes, string[] Problems);
}
