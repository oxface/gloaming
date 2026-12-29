using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gloaming.ArchitectureTests;

// AwaitAndTranslateAsync awaits a task that its caller started, so what a call throws before it
// returns a task escapes the translation. An override of a driver method can do that, and so can
// consumer code. An async method puts every exception into its task, so the work starts in one. What a
// name means is read from the compiled sources, and a call that does not bind is refused.
public sealed class TranslatedCallTests
{
    private const string Translation = "AwaitAndTranslateAsync";

    private static readonly string[] DriverTypes =
    [
        "System.Data.Common.DbCommand",
        "System.Data.Common.DbConnection",
        "System.Data.Common.DbDataReader",
        "System.Data.Common.DbTransaction",
    ];

    // The names that the SDK imports into every file.
    private const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private static readonly Lazy<IReadOnlyList<PortableExecutableReference>> References = new(() =>
        [
            .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path)),
        ]
    );

    [Fact]
    public void TranslatedWork_InEveryPackage_StartsInAnAsyncMethod()
    {
        (string Place, string? Problem)[] works =
        [
            .. RepositoryProjects.Packages.Values.SelectMany(package =>
                Works(
                    Path.GetFileNameWithoutExtension(package.FilePath!),
                    [
                        .. RepositorySources
                            .Files(Path.GetDirectoryName(package.FilePath)!)
                            .Select(file => (file, File.ReadAllText(file))),
                    ]
                )
            ),
        ];

        Assert.NotEmpty(works);
        Assert.Empty(
            works.Where(work => work.Problem is not null).Select(x => $"{x.Place}: {x.Problem}")
        );
    }

    [Theory]
    [InlineData("DriverCallCancellation", "LocalAsync()")]
    [InlineData("DatabaseCancellation", "StaticAsync(command, token)")]
    [InlineData("DatabaseCancellation", "(Task)(LocalAsync())")]
    [InlineData("DatabaseCancellation", "Task.FromException(new Exception())")]
    [InlineData("CallerCancellation", "LocalPlain()")]
    public void Work_ThatItsTranslatorTakes_IsAccepted(string translator, string work) =>
        Assert.Null(SampleProblem($"{translator}.{Translation}({work}, token)"));

    [Theory]
    [InlineData("DriverCallCancellation", "command.ExecuteNonQueryAsync(token)")]
    [InlineData("DatabaseCancellation", "(Task)command.ExecuteScalarAsync(token)")]
    [InlineData("DatabaseCancellation", "reader.ReadAsync(token)")]
    [InlineData("DatabaseCancellation", "connection.OpenAsync(token)")]
    [InlineData("DatabaseCancellation", "connection.BeginTransactionAsync(token).AsTask()")]
    [InlineData("DriverCallCancellation", "transaction.RollbackAsync(token)")]
    [InlineData("CallerCancellation", "command.ExecuteNonQueryAsync(token)")]
    [InlineData("CallerCancellation", "connection.BeginTransactionAsync(token).AsTask()")]
    [InlineData("DatabaseCancellation", "LocalPlain()")]
    [InlineData("DatabaseCancellation", "VirtualAsync()")]
    [InlineData("DatabaseCancellation", "token.CanBeCanceled ? LocalAsync() : LocalAsync()")]
    [InlineData("DatabaseCancellation", "Unknown()")]
    [InlineData("DatabaseCancellation", "Task.FromResult(command.ExecuteNonQuery())")]
    [InlineData("DatabaseCancellation", "AwaitAsync(command.ExecuteNonQueryAsync(token))")]
    public void Work_ThatCanThrowBeforeItsTask_IsRefused(string translator, string work) =>
        Assert.NotNull(SampleProblem($"{translator}.{Translation}({work}, token)"));

    // A private method can pass the work of its callers on. Each of its calls then answers for it.
    [Theory]
    [InlineData("private", "PassAsync(token, LocalAsync())", true)]
    [InlineData("private", "PassAsync(work: LocalAsync(), token: token)", true)]
    [InlineData("private", "PassAsync(token, command.ExecuteNonQueryAsync(token))", false)]
    [InlineData("private", "Task.Run(() => (object)PassAsync)", false)]
    [InlineData("public", "PassAsync(token, LocalAsync())", false)]
    [InlineData(
        "private",
        "((Func<Task<int>, Task<int>>)(work => DatabaseCancellation.AwaitAndTranslateAsync(work, token)))(command.ExecuteNonQueryAsync(token))",
        false
    )]
    public void Work_ThatAMethodPassesOn_IsReadWhereThatMethodIsCalled(
        string access,
        string call,
        bool accepted
    ) => Assert.Equal(accepted, SampleProblem(call, access) is null);

    private static string? SampleProblem(string call, string access = "private")
    {
        string source = $$"""
            using System.Data.Common;
            using Gloaming.AdoNet.StorageAuthoring;
            using Gloaming.EntityFrameworkCore.CapabilityAuthoring;

            public class Sample
            {
                protected virtual async Task<int> VirtualAsync() => await Task.FromResult(1);

                private static async Task<int> StaticAsync(DbCommand command, CancellationToken token) =>
                    await command.ExecuteNonQueryAsync(token);

                private static async Task<int> AwaitAsync(Task<int> work) => await work;

                {{access}} static Task<int> PassAsync(CancellationToken token, Task<int> work) =>
                    DriverCallCancellation.AwaitAndTranslateAsync(work, token);

                private async Task CallAsync(
                    DbCommand command,
                    DbDataReader reader,
                    DbConnection connection,
                    DbTransaction transaction,
                    CancellationToken token
                )
                {
                    await {{call}};

                    async Task<int> LocalAsync() => await command.ExecuteNonQueryAsync(token);
                    Task<int> LocalPlain() => command.ExecuteNonQueryAsync(token);
                }
            }
            """;
        return Works("Sample", [("Sample.cs", source)])
            .Select(work => work.Problem)
            .FirstOrDefault(problem => problem is not null);
    }

    // The work of each call of a translator, with what is wrong with it.
    private static IEnumerable<(string Place, string? Problem)> Works(
        string assembly,
        IReadOnlyList<(string Path, string Text)> files
    )
    {
        if (!files.Any(file => file.Text.Contains(Translation, StringComparison.Ordinal)))
            return [];

        CompilationUnitSyntax[][] variants =
        [
            .. files
                .Append(("GlobalUsings.cs", GlobalUsings))
                .Select(file => RepositorySources.Trees(file.Item2, file.Item1).ToArray()),
        ];

        // Every variant of a file is compiled once, beside one variant of each other file.
        return Enumerable
            .Range(0, variants.Max(file => file.Length))
            .SelectMany(variant =>
                Works(
                    CSharpCompilation.Create(
                        assembly,
                        variants.Select(file =>
                            file[Math.Min(variant, file.Length - 1)].SyntaxTree
                        ),
                        References.Value.Where(reference =>
                            Path.GetFileNameWithoutExtension(reference.FilePath) != assembly
                        ),
                        new(OutputKind.DynamicallyLinkedLibrary)
                    )
                )
            )
            .Distinct();
    }

    private static IEnumerable<(string Place, string? Problem)> Works(CSharpCompilation compilation)
    {
        // The methods whose calls hand over work, with the position of its parameter.
        Queue<(IMethodSymbol? Method, string Name, int Work)> handOvers = new([
            (null, Translation, 0),
        ]);
        HashSet<ISymbol> seen = new(SymbolEqualityComparer.Default);
        while (handOvers.TryDequeue(out var handOver))
            foreach (var tree in compilation.SyntaxTrees)
            {
                var model = compilation.GetSemanticModel(tree);
                foreach (
                    var name in tree.GetRoot(TestContext.Current.CancellationToken)
                        .DescendantNodes()
                        .OfType<SimpleNameSyntax>()
                        .Where(name => name.Identifier.ValueText == handOver.Name)
                )
                {
                    var info = model.GetSymbolInfo(name, TestContext.Current.CancellationToken);
                    var called = info.Symbol as IMethodSymbol;
                    // Another method of the same name.
                    if (
                        handOver.Method is not null
                        && called is not null
                        && !Same(called, handOver.Method)
                    )
                        continue;

                    string? problem =
                        called is null ? "the call does not bind"
                        : Argument(name, called.Parameters[handOver.Work]) is not { } work
                            ? "the method is not called here, so its work is not known"
                        : Problem(model, work, called, out var passedOn) is { } found ? found
                        : passedOn is not null && seen.Add(passedOn)
                            ? Enqueue((IMethodSymbol)passedOn.ContainingSymbol, passedOn.Ordinal)
                        : null;
                    var line = name.GetLocation().GetLineSpan();
                    yield return (
                        $"{Path.GetFileName(line.Path)}:{line.StartLinePosition.Line + 1}",
                        problem
                    );
                }
            }

        string? Enqueue(IMethodSymbol method, int work)
        {
            handOvers.Enqueue((method, method.Name, work));
            return null;
        }
    }

    // The argument for the parameter, when the name is the method of a call.
    private static ExpressionSyntax? Argument(SimpleNameSyntax name, IParameterSymbol parameter)
    {
        ExpressionSyntax method =
            name.Parent is MemberAccessExpressionSyntax access && access.Name == name
                ? access
                : name;
        if (method.Parent is not InvocationExpressionSyntax call || call.Expression != method)
            return null;

        var arguments = call.ArgumentList.Arguments;
        return (
            arguments.FirstOrDefault(argument =>
                argument.NameColon?.Name.Identifier.ValueText == parameter.Name
            ) ?? arguments.ElementAtOrDefault(parameter.Ordinal)
        )?.Expression;
    }

    private static string? Problem(
        SemanticModel model,
        ExpressionSyntax work,
        IMethodSymbol receiver,
        out IParameterSymbol? passedOn
    )
    {
        passedOn = null;
        while (work is ParenthesizedExpressionSyntax or CastExpressionSyntax)
            work = work is CastExpressionSyntax cast
                ? cast.Expression
                : ((ParenthesizedExpressionSyntax)work).Expression;

        switch (model.GetSymbolInfo(work, TestContext.Current.CancellationToken).Symbol)
        {
            // A translator's own parameter is the work that its caller answers for.
            case IParameterSymbol parameter
                when parameter.ContainingSymbol.Name == Translation && IsTranslator(parameter):
                return null;
            // The calls of a lambda can't be found by its name.
            case IParameterSymbol { ContainingSymbol: IMethodSymbol method } parameter
                when method.MethodKind == MethodKind.LocalFunction
                    || method.MethodKind == MethodKind.Ordinary
                        && method.DeclaredAccessibility == Accessibility.Private:
                passedOn = parameter;
                return null;
            case IMethodSymbol method:
                return IsDriverCall(work, method, model)
                        ? $"{method.Name} starts a driver call outside an async method"
                    // EF's own calls are its translator's subject, and most of them are not async.
                    : receiver.ContainingType.Name == "CallerCancellation" ? null
                    : work.DescendantNodes().OfType<InvocationExpressionSyntax>().Any()
                        ? $"a call in the arguments or the receiver of {method.Name} runs before its task"
                    : IsFinished(method) || IsAsync(method) ? null
                    : $"{method.Name} is not an async method that no override replaces";
            default:
                return "the work is not a call that can be read";
        }
    }

    private static bool IsTranslator(IParameterSymbol parameter) =>
        parameter.ContainingType.ContainingNamespace.ToDisplayString()
            is "Gloaming.AdoNet.StorageAuthoring"
                or "Gloaming.EntityFrameworkCore.CapabilityAuthoring";

    private static bool IsAsync(IMethodSymbol method) =>
        method.IsAsync
        && !method.IsVirtual
        && !method.IsAbstract
        && (!method.IsOverride || method.IsSealed);

    // A task that Task makes of a result that is there already.
    private static bool IsFinished(IMethodSymbol method) =>
        method.ContainingType.ToDisplayString() == "System.Threading.Tasks.Task"
        && method.Name is "FromException" or "FromResult" or "FromCanceled";

    // Also behind the conversion of a ValueTask.
    private static bool IsDriverCall(
        ExpressionSyntax work,
        IMethodSymbol method,
        SemanticModel model
    )
    {
        for (var type = method.ContainingType; type is not null; type = type.BaseType)
            if (DriverTypes.Contains(type.ToDisplayString(), StringComparer.Ordinal))
                return true;

        return method.Name == "AsTask"
            && work
                is InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Expression: var converted }
                }
            && model.GetSymbolInfo(converted, TestContext.Current.CancellationToken).Symbol
                is IMethodSymbol inner
            && IsDriverCall(converted, inner, model);
    }

    private static bool Same(IMethodSymbol called, IMethodSymbol method) =>
        SymbolEqualityComparer.Default.Equals(called.OriginalDefinition, method.OriginalDefinition);
}
