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
    internal const string CapabilityKey = "tenant-ownership";
    internal const string PropertyAnnotation = "Gloaming:TenantOwnershipProperty";
    internal const string FilterAnnotation = "Gloaming:TenantOwnershipFilter";

    internal static TenantOwnershipException Invalid(
        IReadOnlyEntityType entity,
        string? property,
        string detail
    ) => new(TenantOwnershipFailure.InvalidConfiguration, entity.Name, property, detail);

    // The constant's type decides, because the filter's own constant holds no context instance.
    internal static bool IsContextMember(Expression expression) =>
        expression is MemberExpression { Expression: ConstantExpression context }
        && context.Type.IsAssignableTo(typeof(DbContext));

    // EF reads a filter's context member from the querying context when that is of the constant's
    // type, and from the constant's value otherwise. A null value makes EF refuse the query of
    // any other context type, instead of filtering by the tenant of the context that built the
    // model.
    internal static Expression WithoutContextInstance(Expression contextMember)
    {
        var member = (MemberExpression)contextMember;
        return member.Update(Expression.Constant(null, member.Expression!.Type));
    }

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
        )
        {
            throw Invalid(
                entity,
                propertyName,
                "The ownership filter was removed or doesn't compare the owner with a member of the DbContext instance."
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
