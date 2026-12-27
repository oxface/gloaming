using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;

namespace Gloaming.ArchitectureTests;

// Enforces the Delegates, Tuples and Attributes rules of docs/conventions/dotnet.md on every
// shipping package, by shape: on each public or protected type, and on the types of its bases,
// parameters, results, properties, fields and events. The numbered kinds are those of the Delegates
// rule. Review holds what a signature does not show: that the consumer supplies a delegate of kind
// 4 and Gloaming calls it, synchronously; that it is pure; that no type in it hides an asynchronous
// operation, a resource or the service provider; that a consumer would not register it in DI or
// test it alone; and that an attribute is read from the endpoint's metadata only.
public sealed class PublicApiShapeTests
{
    private const BindingFlags Declared =
        BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.DeclaredOnly;

    // The assembly that a package compiles against when it works with endpoints and their metadata.
    private static readonly string EndpointMetadataAssembly = typeof(EndpointMetadataCollection)
        .Assembly.GetName()
        .Name!;

    public static TheoryData<string> AdmittedMembers =>
        Members(typeof(PublicApiShapeSamples.IAdmitted));

    public static TheoryData<string> RefusedDelegates =>
        Members(typeof(PublicApiShapeSamples.IRefusedDelegates));

    public static TheoryData<string> RefusedTuples =>
        Members(typeof(PublicApiShapeSamples.IRefusedTuples));

    [Fact]
    public void PublicSurface_OfShippingPackages_FollowsTheDelegateTupleAndAttributeRules()
    {
        var types = RepositoryProjects
            .Packages.Keys.Select(Assembly.Load)
            .SelectMany(assembly => assembly.GetExportedTypes())
            .ToArray();
        string[] violations = Violations(types);

        Assert.NotEmpty(types);
        Assert.True(
            violations.Length == 0,
            "Public API shape violations (docs/conventions/dotnet.md, Delegates, Tuples and Attributes):"
                + Environment.NewLine
                + string.Join(Environment.NewLine, violations)
        );
    }

    [Theory]
    [MemberData(nameof(AdmittedMembers))]
    public void MemberShape_ThatTheRulesAdmit_IsNoViolation(string member) =>
        Assert.Empty(Violations(typeof(PublicApiShapeSamples.IAdmitted), member));

    [Theory]
    [MemberData(nameof(RefusedDelegates))]
    public void DelegateShape_OfNoneOfTheFourKinds_IsAViolation(string member) =>
        Assert.StartsWith(
            "Delegates: ",
            Assert.Single(Violations(typeof(PublicApiShapeSamples.IRefusedDelegates), member)),
            StringComparison.Ordinal
        );

    [Theory]
    [MemberData(nameof(RefusedTuples))]
    public void TupleShape_AnywhereInASignature_IsAViolation(string member) =>
        Assert.StartsWith(
            "Tuples: ",
            Assert.Single(Violations(typeof(PublicApiShapeSamples.IRefusedTuples), member)),
            StringComparison.Ordinal
        );

    [Theory]
    [InlineData(typeof(PublicApiShapeSamples.FrameworkOverride))]
    [InlineData(typeof(PublicApiShapeSamples.FrameworkImplementation))]
    [InlineData(typeof(PublicApiShapeSamples.EndpointAttribute))]
    [InlineData(typeof(PublicApiShapeSamples.ActionAttribute))]
    public void TypeShape_ThatTheRulesAdmit_IsNoViolation(Type type) =>
        Assert.Empty(Violations([type]));

    [Theory]
    [InlineData(typeof(PublicApiShapeSamples.CustomFunction), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.ConstructorParameter), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.Field), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.ProtectedMember), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.PropertyWithAPrivateSetter), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.IIndexer), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.BaseType), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.INestedProvider), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.ConversionOperator), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.ProtectedNestedType), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.ProtectedNestedFunction), "Delegates: ")]
    [InlineData(typeof(PublicApiShapeSamples.AnyTargetAttribute), "Attributes: ")]
    [InlineData(typeof(PublicApiShapeSamples.AssemblyMarkAttribute), "Attributes: ")]
    [InlineData(typeof(PublicApiShapeSamples.EndpointOrParameterAttribute), "Attributes: ")]
    // It goes on methods, but it is declared outside ASP.NET Core, where xUnit finds tests by it.
    [InlineData(typeof(FactAttribute), "Attributes: ")]
    public void TypeShape_ThatTheRulesRefuse_IsAViolation(Type type, string rule) =>
        Assert.StartsWith(rule, Assert.Single(Violations([type])), StringComparison.Ordinal);

    private static TheoryData<string> Members(Type samples) =>
        new(
            samples
                .GetMembers(Declared)
                .Where(member => member is not MethodInfo { IsSpecialName: true })
                .Select(member => member.Name)
        );

    private static IEnumerable<string> Violations(Type type, string member) =>
        MemberViolations(type, Format(type), Assert.Single(type.GetMember(member, Declared)));

    private static string[] Violations(IEnumerable<Type> types) =>
        types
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

        if (typeof(Attribute).IsAssignableFrom(type) && !IsEndpointMetadata(type))
            yield return $"Attributes: {name}: custom attribute";

        foreach (var inherited in type.GetInterfaces().Append(type.BaseType))
        {
            if (inherited is not null)
            {
                foreach (string violation in Slot($"{name} base type", inherited))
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
            // GetExportedTypes leaves out a protected nested type and what is nested in it.
            case Type nested
                when nested.IsNestedPublic || nested.IsNestedFamily || nested.IsNestedFamORAssem:
                return TypeViolations(nested);
            // An accessor has a special name too, and is checked with its property or event. A
            // record's Deconstruct repeats the positional properties, which are checked.
            case MethodInfo method
                when Visible(method)
                    && (
                        !method.IsSpecialName
                        || method.Name.StartsWith("op_", StringComparison.Ordinal)
                    )
                    && !method.IsDefined(typeof(CompilerGeneratedAttribute)):
                if (Mandated(type, method))
                    return [];

                string methodName =
                    $"{name}.{method.Name}{Arguments(method)}{ParameterList(method)}";
                return Slot($"{methodName} return", method.ReturnType)
                    .Concat(Parameters(methodName, method));
            case PropertyInfo property
                when property.GetAccessors(nonPublic: true).Any(Visible)
                    && !property
                        .GetAccessors(nonPublic: true)
                        .Any(accessor => Mandated(type, accessor)):
                return Slot(
                        $"{name}.{property.Name}",
                        property.PropertyType,
                        supplied: property.SetMethod is { } setter && Visible(setter)
                    )
                    .Concat(
                        property
                            .GetIndexParameters()
                            .SelectMany(parameter =>
                                Slot(
                                    $"{name}.{property.Name}[{parameter.Name}]",
                                    parameter.ParameterType,
                                    supplied: true
                                )
                            )
                    );
            case FieldInfo field when field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly:
                return Slot($"{name}.{field.Name}", field.FieldType);
            case EventInfo @event when @event.AddMethod is { } add && Visible(add):
                return Slot($"{name}.{@event.Name}", @event.EventHandlerType!);
            default:
                return [];
        }
    }

    private static IEnumerable<string> Parameters(string member, MethodBase method) =>
        method
            .GetParameters()
            .SelectMany(parameter =>
                Slot(
                    $"{member} parameter {parameter.Name}",
                    parameter.ParameterType,
                    supplied: true,
                    parameter.Name
                )
            );

    // One violation per rule and slot, however often the slot's type repeats the shape. A slot is
    // supplied when its value comes from the caller: a parameter or a property with a setter.
    private static IEnumerable<string> Slot(
        string slot,
        Type type,
        bool supplied = false,
        string? parameter = null
    )
    {
        var parts = Parts(type);
        if (parts.Any(IsTuple))
            yield return $"Tuples: {slot}: tuple";

        if (
            parts.Any(part =>
                IsExpression(part)
                    ? !IsMemberSelector(part)
                    : IsDelegate(part) && !AllowedDelegate(part, type, supplied, parameter)
            )
        )
            yield return $"Delegates: {slot}: delegate";
    }

    // The type and every type in its generic arguments, arrays and references, and for a type
    // parameter those in its constraints. The delegate of an Expression is judged with the
    // Expression, so only the types in the delegate's own signature are parts.
    private static HashSet<Type> Parts(Type type)
    {
        HashSet<Type> parts = [];
        Stack<Type> pending = new([type]);
        while (pending.TryPop(out var part))
        {
            if (part.HasElementType)
            {
                pending.Push(part.GetElementType()!);
                continue;
            }

            // A constraint can name its own type parameter, as in where T : IComparable<T>.
            if (!parts.Add(part))
                continue;

            var inner = part switch
            {
                { IsGenericParameter: true } => part.GetGenericParameterConstraints(),
                _ when IsExpression(part) => part.GetGenericArguments()[0].GetGenericArguments(),
                _ => part.GetGenericArguments(),
            };
            foreach (var next in inner)
                pending.Push(next);
        }

        return parts;
    }

    private static bool IsTuple(Type type) =>
        type.Namespace == "System"
        && (
            type.Name.StartsWith("ValueTuple", StringComparison.Ordinal)
            || type.Name.StartsWith("Tuple`", StringComparison.Ordinal)
        );

    private static bool IsDelegate(Type type) => typeof(Delegate).IsAssignableFrom(type);

    private static bool IsExpression(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Expression<>);

    // Each kind is the slot's own type: a delegate inside another type, such as a list, is none.
    private static bool AllowedDelegate(Type part, Type slotType, bool supplied, string? parameter)
    {
        if (part != slotType)
            return false;

        // Kind 3: the delegate that ASP.NET Core mandates. No shape tells a mandated delegate from
        // one that a framework only offers.
        if (part == typeof(RequestDelegate))
            return true;

        return IsConfigureCallback(part, parameter) || (supplied && IsSelectorOrFactory(part));
    }

    // Kind 1: a parameter named configure* that takes one options or builder object, which is no
    // resource. Nothing in it is asynchronous or the service provider.
    private static bool IsConfigureCallback(Type type, string? parameter) =>
        parameter?.StartsWith("configure", StringComparison.Ordinal) == true
        && type.IsGenericType
        && type.GetGenericTypeDefinition() == typeof(Action<>)
        && !Parts(type).Any(part => IsAsynchronous(part) || IsServiceProvider(part))
        && !IsResource(type.GetGenericArguments()[0]);

    // Kind 2: the caller writes the selector as a lambda. It names a member and opens nothing, so
    // unlike in kind 4 the member may be a resource.
    private static bool IsMemberSelector(Type expression) =>
        IsSelector(expression.GetGenericArguments()[0]);

    // Kind 4: the result is nothing that Gloaming would have to release. The argument may be such a
    // resource: the delegate is lent it for one call and does not hold it.
    private static bool IsSelectorOrFactory(Type type) =>
        IsSelector(type) && !IsResource(type.GetGenericArguments()[^1]);

    // A Func of at most one argument. Nothing in it is asynchronous or the service provider.
    private static bool IsSelector(Type type)
    {
        if (!type.IsGenericType)
            return false;

        var definition = type.GetGenericTypeDefinition();
        return (definition == typeof(Func<>) || definition == typeof(Func<,>))
            && !Parts(type).Any(part => IsAsynchronous(part) || IsServiceProvider(part));
    }

    // An awaitable, by the method that await calls, or an asynchronous sequence or its enumerator.
    private static bool IsAsynchronous(Type type) =>
        type.GetMethod(nameof(Task.GetAwaiter), Type.EmptyTypes) is not null
        || type.GetInterfaces()
            .Append(type)
            .Any(contract =>
                contract.IsGenericType
                && (
                    contract.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>)
                    || contract.GetGenericTypeDefinition() == typeof(IAsyncEnumerator<>)
                )
            );

    // Something to release: the type itself. A type argument doesn't show whether the type holds
    // one: a lazy connection does, a builder for a context doesn't, so review judges those. A
    // sequence of a resource, such as an array, or a nullable one is that resource. A sequence is
    // looked into one level deep, because a type can be a sequence of itself.
    private static bool IsResource(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.GetInterfaces()
            .Append(type)
            .Where(contract =>
                contract.IsGenericType
                && contract.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            )
            .Select(sequence => sequence.GetGenericArguments()[0])
            .Append(type)
            .Any(item =>
                typeof(IDisposable).IsAssignableFrom(item)
                || typeof(IAsyncDisposable).IsAssignableFrom(item)
            );
    }

    private static bool IsServiceProvider(Type type) =>
        typeof(IServiceProvider).IsAssignableFrom(type);

    // Endpoint metadata: the attribute's assembly works with ASP.NET Core endpoints, and the
    // attribute goes only where ASP.NET Core collects them, on the handler method and its class.
    private static bool IsEndpointMetadata(Type attribute) =>
        attribute
            .Assembly.GetReferencedAssemblies()
            .Any(reference => reference.Name == EndpointMetadataAssembly)
        && (
            attribute.GetCustomAttribute<AttributeUsageAttribute>()!.ValidOn
            & ~(AttributeTargets.Class | AttributeTargets.Method)
        ) == 0;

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

    // The samples stand for a package's own types.
    private static bool IsGloaming(Assembly assembly) =>
        assembly == typeof(PublicApiShapeSamples).Assembly
        || RepositoryProjects.Packages.ContainsKey(assembly.GetName().Name!);

    private static string Arguments(MethodInfo method) =>
        method.IsGenericMethodDefinition
            ? $"<{string.Join(",", method.GetGenericArguments().Select(argument => argument.Name))}>"
            : "";

    // Every parameter name, so that a violation tells which overload it is.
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
