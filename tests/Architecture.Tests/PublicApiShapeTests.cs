using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Gloaming.ArchitectureTests;

// Enforces the Delegates, Tuples and Attributes rules of docs/conventions/dotnet.md on the public
// and protected surface of every shipping package. The exceptions, each with its reason, are in
// PublicApiShapeTests.Allowed.cs.
public sealed partial class PublicApiShapeTests
{
    private const BindingFlags Declared =
        BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.DeclaredOnly;

    // Kind 3 delegates: the next step an ASP.NET Core middleware constructor must take.
    private static readonly HashSet<string?> FrameworkDelegates =
    [
        "Microsoft.AspNetCore.Http.RequestDelegate",
    ];

    [Fact]
    public void PublicSurface_OfShippingPackages_BreaksDelegateTupleAndAttributeRulesOnlyWhereAllowed()
    {
        string[] violations = Violations();
        string[] unexpected = violations
            .Where(violation => !Allowed.ContainsKey(violation))
            .ToArray();

        Assert.True(
            unexpected.Length == 0,
            "Public API shape violations (docs/conventions/dotnet.md, Delegates, Tuples and Attributes):"
                + Environment.NewLine
                + string.Join(Environment.NewLine, unexpected)
        );
    }

    [Fact]
    public void AllowedShapeViolation_ListedAsAnException_StillExists()
    {
        HashSet<string> violations = [.. Violations()];
        string[] stale = Allowed.Keys.Where(entry => !violations.Contains(entry)).ToArray();

        Assert.True(
            stale.Length == 0,
            "Allowed violations that no longer exist; remove them from the list:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, stale)
        );
    }

    private static string[] Violations() =>
        RepositoryProjects
            .Packages.Keys.Select(Assembly.Load)
            .SelectMany(assembly => assembly.GetExportedTypes())
            .SelectMany(TypeViolations)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static IEnumerable<string> TypeViolations(Type type)
    {
        string name = Format(type);
        if (typeof(Delegate).IsAssignableFrom(type))
        {
            yield return $"Delegates: {name}: custom delegate type";
            yield break;
        }

        if (typeof(Attribute).IsAssignableFrom(type))
            yield return $"Attributes: {name}: custom attribute";

        foreach (var inherited in type.GetInterfaces().Append(type.BaseType))
        {
            if (inherited is not null)
            {
                foreach (string violation in Slot($"{name} base type", inherited, null))
                    yield return violation;
            }
        }

        foreach (var member in type.GetMembers(Declared))
        {
            foreach (string violation in MemberViolations(type, name, member))
                yield return violation;
        }
    }

    private static IEnumerable<string> MemberViolations(Type type, string name, MemberInfo member)
    {
        switch (member)
        {
            case ConstructorInfo constructor when Visible(constructor):
                return Parameters($"{name}..ctor{ParameterList(constructor)}", constructor);
            // A record's Deconstruct repeats the positional properties, which are checked.
            case MethodInfo method
                when Visible(method)
                    && !method.IsSpecialName
                    && !method.IsDefined(typeof(CompilerGeneratedAttribute)):
                if (Mandated(type, method))
                    return [];

                string methodName =
                    $"{name}.{method.Name}{Arguments(method)}{ParameterList(method)}";
                return Slot($"{methodName} return", method.ReturnType, null)
                    .Concat(Parameters(methodName, method));
            case PropertyInfo property
                when property.GetAccessors(nonPublic: true).Any(Visible)
                    && !property
                        .GetAccessors(nonPublic: true)
                        .Any(accessor => Mandated(type, accessor)):
                return Slot($"{name}.{property.Name}", property.PropertyType, null)
                    .Concat(
                        property
                            .GetIndexParameters()
                            .SelectMany(parameter =>
                                Slot(
                                    $"{name}.{property.Name}[{parameter.Name}]",
                                    parameter.ParameterType,
                                    null
                                )
                            )
                    );
            case FieldInfo field when field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly:
                return Slot($"{name}.{field.Name}", field.FieldType, null);
            case EventInfo @event when @event.AddMethod is { } add && Visible(add):
                return Slot($"{name}.{@event.Name}", @event.EventHandlerType!, null);
            default:
                return [];
        }
    }

    private static IEnumerable<string> Parameters(string member, MethodBase method) =>
        method
            .GetParameters()
            .SelectMany(parameter =>
                Slot($"{member} parameter {parameter.Name}", parameter.ParameterType, parameter)
            );

    // One violation per rule and slot, however often the slot's type repeats the shape.
    private static IEnumerable<string> Slot(string slot, Type type, ParameterInfo? parameter)
    {
        var parts = Parts(type).ToArray();
        if (parts.Any(IsTuple))
            yield return $"Tuples: {slot}: tuple";

        if (parts.Any(part => IsDelegate(part) && !AllowedDelegate(part, type, parameter)))
            yield return $"Delegates: {slot}: delegate";
    }

    // The type and every type in its generic arguments, arrays and references, except the
    // delegate inside an Expression, which is a selector the caller writes as a lambda.
    private static IEnumerable<Type> Parts(Type type)
    {
        if (type.HasElementType)
        {
            foreach (var part in Parts(type.GetElementType()!))
                yield return part;

            yield break;
        }

        if (type.IsGenericParameter)
            yield break;

        yield return type;
        if (!type.IsGenericType || type.GetGenericTypeDefinition() == typeof(Expression<>))
            yield break;

        foreach (var argument in type.GetGenericArguments())
        {
            foreach (var part in Parts(argument))
                yield return part;
        }
    }

    private static bool IsTuple(Type type) =>
        type.Namespace == "System"
        && (
            type.Name.StartsWith("ValueTuple", StringComparison.Ordinal)
            || type.Name.StartsWith("Tuple`", StringComparison.Ordinal)
        );

    private static bool IsDelegate(Type type) => typeof(Delegate).IsAssignableFrom(type);

    private static bool AllowedDelegate(Type part, Type slotType, ParameterInfo? parameter)
    {
        // Kind 3: a delegate the host framework mandates. Only the named ones count: other
        // framework delegates, such as ObjectFactory, can take IServiceProvider or return a task.
        if (part == slotType && FrameworkDelegates.Contains(part.FullName))
            return true;

        // Kind 1: a configure callback: a parameter named configure* that takes one options or
        // builder object.
        return part == slotType
            && parameter?.Name?.StartsWith("configure", StringComparison.Ordinal) == true
            && part.IsGenericType
            && part.GetGenericTypeDefinition() == typeof(Action<>)
            && part.GetGenericArguments()[0] != typeof(IServiceProvider);
    }

    // Kind 3: a member whose signature a framework type declares: an override of a framework
    // member or the implementation of a framework interface.
    private static bool Mandated(Type type, MethodInfo method)
    {
        if (!IsGloaming(method.GetBaseDefinition().DeclaringType!.Assembly))
            return true;

        // An interface declares its own members; one that extends a framework interface (such
        // as IAsyncDisposable) implements none of them and has no interface map.
        return !type.IsInterface
            && type.GetInterfaces()
                .Where(contract => !IsGloaming(contract.Assembly))
                .Any(contract => type.GetInterfaceMap(contract).TargetMethods.Contains(method));
    }

    private static bool Visible(MethodBase method) =>
        method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    private static bool IsGloaming(Assembly assembly) =>
        RepositoryProjects.Packages.ContainsKey(assembly.GetName().Name!);

    private static string Arguments(MethodInfo method) =>
        method.IsGenericMethodDefinition
            ? $"<{string.Join(",", method.GetGenericArguments().Select(argument => argument.Name))}>"
            : "";

    // Every parameter name, so that each overload has its own entry.
    private static string ParameterList(MethodBase method) =>
        $"({string.Join(", ", method.GetParameters().Select(parameter => parameter.Name))})";

    private static string Format(Type type)
    {
        string name = type.Name;
        int arity = name.IndexOf('`', StringComparison.Ordinal);
        if (arity >= 0)
            name = name[..arity];

        // A nested type's own generic parameters follow its declaring type's.
        var arguments = type.GetGenericArguments()
            .Skip(type.DeclaringType?.GetGenericArguments().Length ?? 0)
            .Select(argument => argument.Name)
            .ToArray();
        if (arguments.Length > 0)
            name += $"<{string.Join(",", arguments)}>";

        return type.DeclaringType is { } declaring
            ? $"{Format(declaring)}.{name}"
            : $"{type.Namespace}.{name}";
    }
}
