using System.CodeDom.Compiler;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Gloaming.ArchitectureTests;

// Enforces the tags of the XML documentation and Positional parameters rules of
// docs/conventions/dotnet.md on the exported types of every shipping package and their public and
// protected members. The compiler reports a missing <param> (CS1573) or <typeparam> (CS1712) only
// when another one of the same member is documented, and reports no missing <summary> or <returns>
// and no <para> in a summary. A protected nested type and the receiver of an extension block are not
// walked; no package has either.
//
// A member that the compiler generates, such as a record's Equals, has no comment to check, and an
// explicit interface implementation is not public. A member with <inheritdoc/> passes: the XML file
// holds the tag, not the inherited text.
public sealed class PublicDocumentationTests
{
    private const BindingFlags Declared =
        BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.DeclaredOnly;

    private const string LoggingGenerator = "Microsoft.Extensions.Logging.Generators";

    public static TheoryData<string> Packages =>
        new(RepositoryProjects.Packages.Keys.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Packages))]
    public void Parameters_OfPublicMembers_AreDocumented(string package)
    {
        string[] undocumented = Declarations(package)
            .Where(declaration => !declaration.IsInherited)
            .Select(declaration =>
                (
                    declaration.Id,
                    Missing: declaration
                        .Parameters.Where(name => !declaration.Has("param", name))
                        .Concat(
                            declaration.TypeParameters.Where(name =>
                                !declaration.Has("typeparam", name)
                            )
                        )
                        .ToArray()
                )
            )
            .Where(found => found.Missing.Length > 0)
            .Select(found => $"{found.Id}: {string.Join(", ", found.Missing)}")
            .ToArray();

        AssertNone("Members with a parameter that has no <param> or <typeparam>", undocumented);
    }

    // A property is not asked: its summary says what it holds. A Task without a result is a
    // returned value like any other.
    [Theory]
    [MemberData(nameof(Packages))]
    public void ReturnedValues_OfPublicMembers_AreDocumented(string package)
    {
        string[] undocumented = Declarations(package)
            .Where(declaration =>
                declaration.Returns && !declaration.IsInherited && !declaration.Has("returns")
            )
            .Select(declaration => declaration.Id)
            .ToArray();

        AssertNone("Members that return a value and have no <returns>", undocumented);
    }

    // A member without any comment is the compiler's to report (CS1591).
    [Theory]
    [MemberData(nameof(Packages))]
    public void Comments_OfPublicMembers_HaveASummary(string package)
    {
        string[] unsummarized = Declarations(package)
            .Where(declaration =>
                declaration.Comment is not null
                && !declaration.IsInherited
                && !declaration.Has("summary")
            )
            .Select(declaration => declaration.Id)
            .ToArray();

        AssertNone("Comments without <summary> or <inheritdoc/>", unsummarized);
    }

    // Every entry of the file, also an internal member's, except what the logging generator wrote:
    // it puts <para> in the summary of a [LoggerMessage] method, over any comment of the author's.
    [Theory]
    [MemberData(nameof(Packages))]
    public void Summaries_InShippingPackages_HaveNoParagraph(string package)
    {
        var assembly = Assembly.Load(package);
        var generated = assembly
            .GetTypes()
            .SelectMany(type => type.GetMethods(Declared))
            .Where(method =>
                method.GetCustomAttribute<GeneratedCodeAttribute>()?.Tool == LoggingGenerator
            )
            .Select(Id)
            .ToHashSet(StringComparer.Ordinal);
        string[] paragraphs = Comments(assembly)
            .Where(comment =>
                comment.Value.Elements("summary").Descendants("para").Any()
                && !generated.Contains(comment.Key)
            )
            .Select(comment => comment.Key)
            .ToArray();

        AssertNone("Summaries with <para>", paragraphs);
    }

    private static void AssertNone(string rule, string[] violations) =>
        Assert.True(
            violations.Length == 0,
            $"{rule} (docs/conventions/dotnet.md, XML documentation): {violations.Length}"
                + Environment.NewLine
                + string.Join(Environment.NewLine, violations.Order(StringComparer.Ordinal))
        );

    private static Dictionary<string, XElement> Comments(Assembly assembly) =>
        XDocument
            .Load(Path.ChangeExtension(assembly.Location, ".xml"))
            .Descendants("member")
            .ToDictionary(member => (string)member.Attribute("name")!, StringComparer.Ordinal);

    // The exported types of the package and their public and protected members.
    private static IEnumerable<Declaration> Declarations(string package)
    {
        var assembly = Assembly.Load(package);
        var comments = Comments(assembly);
        Declaration Declare(
            string id,
            IEnumerable<ParameterInfo> parameters,
            IEnumerable<Type> typeParameters,
            Type? returned
        ) =>
            new(
                id,
                comments.GetValueOrDefault(id),
                [.. parameters.Select(parameter => parameter.Name!)],
                [.. typeParameters.Select(parameter => parameter.Name)],
                returned is not null && returned != typeof(void)
            );

        foreach (var type in assembly.GetExportedTypes())
        {
            string typeName = type.FullName!.Replace('+', '.');
            // A nested type repeats the type parameters of the type around it.
            var ownTypeParameters = type.GetGenericArguments()
                .Skip(type.DeclaringType?.GetGenericArguments().Length ?? 0);

            // A delegate's comment is the type's, and its signature is that of Invoke.
            if (type.IsSubclassOf(typeof(Delegate)))
            {
                var invoke = type.GetMethod("Invoke")!;
                yield return Declare(
                    "T:" + typeName,
                    invoke.GetParameters(),
                    ownTypeParameters,
                    invoke.ReturnType
                );
                continue;
            }

            yield return Declare("T:" + typeName, [], ownTypeParameters, null);

            foreach (var member in type.GetMembers(Declared))
            {
                if (member.IsDefined(typeof(CompilerGeneratedAttribute)))
                    continue;

                if (member is MethodBase method && IsVisible(method))
                {
                    // Accessors are documented on their property or event; operators are not.
                    if (
                        method is MethodInfo { IsSpecialName: true }
                        && !method.Name.StartsWith("op_", StringComparison.Ordinal)
                    )
                        continue;

                    var info = method as MethodInfo;
                    yield return Declare(
                        Id(method),
                        method.GetParameters(),
                        info?.GetGenericArguments() ?? [],
                        info?.ReturnType
                    );
                }
                else if (
                    member is PropertyInfo property
                    && property.GetAccessors(nonPublic: true).Any(IsVisible)
                )
                {
                    var indexes = property.GetIndexParameters();
                    yield return Declare(
                        $"P:{typeName}.{property.Name}{Signature(indexes)}",
                        indexes,
                        [],
                        null
                    );
                }
                else if (
                    member is FieldInfo { IsSpecialName: false } field
                    && (field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly)
                )
                {
                    yield return Declare($"F:{typeName}.{field.Name}", [], [], null);
                }
                else if (member is EventInfo added && IsVisible(added.AddMethod!))
                {
                    yield return Declare($"E:{typeName}.{added.Name}", [], [], null);
                }
            }
        }
    }

    private static bool IsVisible(MethodBase method) =>
        method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    // A method or constructor as the XML file names it.
    private static string Id(MethodBase method)
    {
        string name = method is ConstructorInfo ? "#ctor" : method.Name;
        if (method is MethodInfo { IsGenericMethod: true })
            name +=
                "``" + method.GetGenericArguments().Length.ToString(CultureInfo.InvariantCulture);

        string id =
            $"M:{method.DeclaringType!.FullName!.Replace('+', '.')}.{name}"
            + Signature(method.GetParameters());
        return method is MethodInfo { Name: "op_Implicit" or "op_Explicit" } conversion
            ? id + "~" + Reference(conversion.ReturnType)
            : id;
    }

    private static string Signature(ParameterInfo[] parameters) =>
        parameters.Length == 0
            ? ""
            : $"({string.Join(",", parameters.Select(parameter => Reference(parameter.ParameterType)))})";

    // A parameter's type as a documentation ID writes it.
    private static string Reference(Type type)
    {
        if (type.IsGenericParameter)
            return (type.DeclaringMethod is null ? "`" : "``")
                + type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);

        if (type.IsByRef)
            return Reference(type.GetElementType()!) + "@";

        if (type.IsPointer)
            return Reference(type.GetElementType()!) + "*";

        if (type.IsArray)
        {
            string bounds = type.IsSZArray
                ? ""
                : string.Join(",", Enumerable.Repeat("0:", type.GetArrayRank()));
            return $"{Reference(type.GetElementType()!)}[{bounds}]";
        }

        if (!type.IsGenericType)
            return type.FullName!.Replace('+', '.');

        // Each part of a nested name takes its own arguments: Outer{A}.Inner{B}.
        var arguments = new Queue<string>(type.GetGenericArguments().Select(Reference));
        var parts = type.GetGenericTypeDefinition()
            .FullName!.Split('+')
            .Select(part =>
            {
                int tick = part.IndexOf('`', StringComparison.Ordinal);
                if (tick < 0)
                    return part;

                int arity = int.Parse(part[(tick + 1)..], CultureInfo.InvariantCulture);
                string own = string.Join(
                    ",",
                    Enumerable.Range(0, arity).Select(_ => arguments.Dequeue())
                );
                return $"{part[..tick]}{{{own}}}";
            });
        return string.Join(".", parts);
    }

    // One type or member as the XML file names it, with what its comment has to cover.
    private sealed record Declaration(
        string Id,
        XElement? Comment,
        string[] Parameters,
        string[] TypeParameters,
        bool Returns
    )
    {
        public bool IsInherited => Comment?.Element("inheritdoc") is not null;

        // A tag counts when it says something, in text or in an element such as <see>.
        public bool Has(string tag, string? name = null) =>
            Comment
                ?.Elements(tag)
                .Any(element =>
                    (name is null || (string?)element.Attribute("name") == name)
                    && (!string.IsNullOrWhiteSpace(element.Value) || element.HasElements)
                ) == true;
    }
}
