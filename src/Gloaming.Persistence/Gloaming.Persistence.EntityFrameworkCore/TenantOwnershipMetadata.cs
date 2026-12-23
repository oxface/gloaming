using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Persistence.EntityFrameworkCore;

internal static class TenantOwnershipMetadata
{
    private static readonly ConditionalWeakTable<
        IModel,
        Dictionary<IEntityType, Ownership>
    > ValidatedModels = new();
    private static readonly ConditionalWeakTable<
        MemberInfo,
        Func<DbContext, object?>
    > TenantAccessors = new();
    internal const string Capability = "tenant-ownership";
    internal const string PropertyAnnotation = "Gloaming:TenantOwnershipProperty";
    internal const string FilterAnnotation = "Gloaming:TenantOwnershipFilter";
    internal const string ContextMemberAnnotation = "Gloaming:TenantContextMember";

    internal static TenantOwnershipException Invalid(
        IReadOnlyEntityType entity,
        string? property,
        string detail
    ) => new(TenantOwnershipFailure.InvalidConfiguration, entity.Name, property, detail);

    // The declaring type's namespace-qualified name and the member name, without any assembly
    // name or version, so the annotation EF writes into the consumer's snapshots and designers
    // stays the same across assembly versions. Type.FullName assembly-qualifies the type
    // arguments of a generic type, so those are named the same way, recursively. The value is
    // compared only within one model.
    internal static string MemberIdentity(MemberInfo member) =>
        $"{(member.DeclaringType is { } type ? TypeIdentity(type) : null)}|{member.Name}";

    private static string TypeIdentity(Type type)
    {
        if (type.IsArray)
        {
            string rank = new(',', type.GetArrayRank() - 1);
            return $"{TypeIdentity(type.GetElementType()!)}[{rank}]";
        }

        if (!type.IsConstructedGenericType)
            return type.FullName ?? type.Name;

        string arguments = string.Join(',', type.GenericTypeArguments.Select(TypeIdentity));
        return $"{type.GetGenericTypeDefinition().FullName}[{arguments}]";
    }

    internal static bool IsContextMember(Expression expression) =>
        expression is MemberExpression { Expression: ConstantExpression { Value: DbContext } };

    internal static void ValidateTable(IReadOnlyEntityType entity, string property)
    {
        if (!entity.SupportsTenantOwnership())
        {
            throw Invalid(
                entity,
                property,
                "Ownership requires an ordinary, unshared single-table entity."
            );
        }
    }

    // Every tenant-owned entity type of the model with its validated ownership. All inputs are
    // facts of the finalized model, so they are validated once per model; a failure isn't cached.
    internal static Dictionary<IEntityType, Ownership> ValidateModel(IModel model) =>
        ValidatedModels.GetValue(model, static value =>
        {
            Dictionary<IEntityType, Ownership> ownerships = [];
            foreach (var entity in value.GetEntityTypes())
            {
                if (entity.FindAnnotation(PropertyAnnotation)?.Value is string property)
                    ownerships.Add(entity, Validate(entity, property));
            }

            return ownerships;
        });

    private static Ownership Validate(IEntityType entity, string propertyName)
    {
        ValidateTable(entity, propertyName);
        IProperty property = entity.FindProperty(propertyName)
            ?? throw Invalid(entity, propertyName, "The ownership property is not mapped.");
        if (
            property.IsNullable
            || !property.IsConcurrencyToken
            || property.ValueGenerated != ValueGenerated.Never
            || property.GetBeforeSaveBehavior() != PropertySaveBehavior.Save
            || property.GetTypeMapping().Converter is not null
            || property.PropertyInfo is null
        )
        {
            throw Invalid(
                entity,
                propertyName,
                "Ownership property type, generation or concurrency configuration is unsupported."
            );
        }

        string? filterName = entity.FindAnnotation(FilterAnnotation)?.Value as string;
        IQueryFilter? filter = entity
            .GetDeclaredQueryFilters()
            .SingleOrDefault(f => f.Key == filterName);
        LambdaExpression? predicate = filter?.Expression;
        if (
            filterName is null
            || predicate is null
            || predicate.Body
                is not BinaryExpression
                {
                    NodeType: ExpressionType.Equal,
                    Left: MemberExpression left,
                    Right: MemberExpression right
                }
            || left.Expression != predicate.Parameters[0]
            || left.Member != property.PropertyInfo
            || right.Type != property.ClrType
            || !IsContextMember(right)
            || MemberIdentity(right.Member)
                != entity.FindAnnotation(ContextMemberAnnotation)?.Value as string
        )
        {
            throw Invalid(
                entity,
                propertyName,
                "The configured ownership filter was removed or replaced."
            );
        }

        return new(property, right.Member);
    }

    // Reads the operation tenant from the context member the entity's filter compares the owner
    // with, on the saving context. The compiled accessor reads private members too.
    internal static object? ReadTenant(Ownership ownership, DbContext context, IEntityType entity)
    {
        MemberInfo member = ownership.TenantMember;
        if (member.DeclaringType?.IsInstanceOfType(context) != true)
        {
            throw Invalid(
                entity,
                ownership.Property.Name,
                "The saving context does not declare the member the ownership filter reads."
            );
        }

        return TenantAccessors.GetValue(member, static member =>
        {
            var context = Expression.Parameter(typeof(DbContext), "context");
            return Expression
                .Lambda<Func<DbContext, object?>>(
                    Expression.Convert(
                        Expression.MakeMemberAccess(
                            Expression.Convert(context, member.DeclaringType!),
                            member
                        ),
                        typeof(object)
                    ),
                    context
                )
                .Compile();
        })(context);
    }

    // The owner property and the context member its filter reads, the operation tenant.
    internal sealed record Ownership(IProperty Property, MemberInfo TenantMember);
}
