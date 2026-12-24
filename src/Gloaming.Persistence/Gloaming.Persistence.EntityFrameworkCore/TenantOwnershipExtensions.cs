using System.Linq.Expressions;
using System.Reflection;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Query;

namespace Gloaming.Persistence.EntityFrameworkCore;

/// <summary>Native EF ownership filters and tracked-write validation; consumers populate ownership and admit operations.</summary>
public static class TenantOwnershipExtensions
{
    /// <summary>
    /// The name of the ownership query filter when <c>HasTenantOwnership</c> is given none.
    /// </summary>
    /// <remarks>
    /// Pass it to <c>IgnoreQueryFilters</c> to leave out only the ownership filter of a query.
    /// </remarks>
    public const string DefaultFilterName = "TenantOwnership";

    /// <summary>
    /// Reads the property that <see cref="HasTenantOwnership{TEntity, TTenant}"/> declared as the
    /// entity's tenant ownership, or <see langword="null"/> when the entity declares none. Its CLR
    /// type is the ownership key type. Provider integrations use it to find the owner column.
    /// </summary>
    public static IReadOnlyProperty? FindTenantOwnershipProperty(this IReadOnlyEntityType entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        return
            entity.FindAnnotation(TenantOwnershipMetadata.PropertyAnnotation)?.Value is string name
            ? entity.FindProperty(name)
            : null;
    }

    /// <summary>
    /// Reports whether the entity's mapping has a shape that tenant ownership supports: an
    /// ordinary, unshared single-table entity. It excludes view mappings, inheritance, owned
    /// entities and their owners, entity splitting, other entity types on the same table, and
    /// complex values that are neither mapped to JSON nor stored as columns of the entity's table.
    /// </summary>
    /// <remarks>
    /// <see cref="HasTenantOwnership{TEntity, TTenant}"/> and save validation apply this rule.
    /// A row-level security provider applies it to every table it protects, with or without an
    /// ownership declaration, so that the provider and the declaration accept the same tables.
    /// The result describes the current mapping; call it again on the completed model.
    /// </remarks>
    public static bool SupportsTenantOwnership(this IReadOnlyEntityType entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        string? table = entity.GetTableName();
        return table is not null
            && entity.GetViewName() is null
            && entity.BaseType is null
            && !entity.GetDerivedTypes().Any()
            && !entity.IsOwned()
            && !entity.GetReferencingForeignKeys().Any(relationship => relationship.IsOwnership)
            && !entity.GetMappingFragments().Any()
            && ComplexValuesUseTable(entity, StoreObjectIdentifier.Table(table, entity.GetSchema()))
            && !entity
                .Model.GetEntityTypes()
                .Any(other =>
                    other != entity
                    && other.GetTableName() == table
                    && other.GetSchema() == entity.GetSchema()
                );
    }

    private static bool ComplexValuesUseTable(
        IReadOnlyTypeBase type,
        StoreObjectIdentifier table
    ) =>
        type.GetComplexProperties()
            .All(value =>
                value.ComplexType.IsMappedToJson()
                || (
                    !value.IsCollection
                    && value
                        .ComplexType.GetProperties()
                        .All(leaf => leaf.GetColumnName(table) is not null)
                    && ComplexValuesUseTable(value.ComplexType, table)
                )
            );

    /// <summary>
    /// Configures consumer-populated ownership, a named equality filter and an ownership
    /// concurrency token. The key expression must read a member on the DbContext instance.
    /// </summary>
    /// <param name="entity">The tenant-owned entity.</param>
    /// <param name="tenantProperty">Selects the directly mapped ownership property.</param>
    /// <param name="requiredTenant">Reads the required tenant from a member of the context.</param>
    /// <param name="filterName">The name of the ownership query filter, unique on the entity.</param>
    /// <returns><paramref name="entity"/>.</returns>
    public static EntityTypeBuilder<TEntity> HasTenantOwnership<TEntity, TTenant>(
        this EntityTypeBuilder<TEntity> entity,
        Expression<Func<TEntity, TTenant>> tenantProperty,
        Expression<Func<TTenant>> requiredTenant,
        string filterName = DefaultFilterName
    )
        where TEntity : class
        where TTenant : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(tenantProperty);
        ArgumentNullException.ThrowIfNull(requiredTenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(filterName);
        if (
            tenantProperty.Body is not MemberExpression { Member: PropertyInfo member } ownership
            || ownership.Expression != tenantProperty.Parameters[0]
            || entity.Metadata.FindProperty(member.Name)?.PropertyInfo != member
        )
        {
            throw TenantOwnershipMetadata.Invalid(
                entity.Metadata,
                null,
                "Select a directly mapped CLR property."
            );
        }

        TenantOwnershipMetadata.ValidateTable(entity.Metadata, member.Name);
        if (!TenantOwnershipMetadata.IsContextMember(requiredTenant.Body))
        {
            throw TenantOwnershipMetadata.Invalid(
                entity.Metadata,
                member.Name,
                "The key expression must read a member of the DbContext instance."
            );
        }
        if (
            entity.Metadata.FindAnnotation(TenantOwnershipMetadata.PropertyAnnotation) is not null
            || entity.Metadata.GetDeclaredQueryFilters().Any(filter => filter.Key == filterName)
            || entity.Metadata.FindProperty(member.Name)!.GetValueConverter() is not null
            || entity.Metadata.FindProperty(member.Name)!.GetProviderClrType() is not null
        )
        {
            throw TenantOwnershipMetadata.Invalid(
                entity.Metadata,
                member.Name,
                "Ownership/filter registration is duplicated or uses an unsupported converter."
            );
        }

        entity
            .Property(tenantProperty)
            .IsRequired()
            .IsConcurrencyToken()
            .ValueGeneratedNever()
            .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Save);
        var predicate = Expression.Lambda<Func<TEntity, bool>>(
            Expression.Equal(
                tenantProperty.Body,
                TenantOwnershipMetadata.WithoutContextInstance(requiredTenant.Body)
            ),
            tenantProperty.Parameters
        );
        entity.HasQueryFilter(filterName, predicate);
        entity.Metadata.Model.RequireGloamingCapability(
            TenantOwnershipMetadata.CapabilityKey,
            nameof(TenantCapabilityRegistration.AddTenantOwnershipValidation)
        );
        entity.HasAnnotation(TenantOwnershipMetadata.PropertyAnnotation, member.Name);
        entity.HasAnnotation(TenantOwnershipMetadata.FilterAnnotation, filterName);
        return entity;
    }

    /// <summary>
    /// Configures ownership like
    /// <see cref="HasTenantOwnership{TEntity, TTenant}(EntityTypeBuilder{TEntity}, Expression{Func{TEntity, TTenant}}, Expression{Func{TTenant}}, string)"/>
    /// where the model is built outside the context's own <c>OnModelCreating</c>, for example in
    /// an <c>IModelCustomizer</c>. The key expression reads a property or field of its context
    /// parameter, such as <c>context =&gt; context.RequiredTenant</c>.
    /// </summary>
    /// <remarks>
    /// The filter reads the member from the querying context, which must be a
    /// <typeparamref name="TContext"/>, exactly as with a key expression in
    /// <c>OnModelCreating</c>. It doesn't keep <paramref name="context"/>, the instance whose
    /// model is being built, so a cached model never reads the first context's tenant.
    /// Other key expressions, such as a captured value or a chained or computed member, are
    /// rejected as for the other overload.
    /// </remarks>
    /// <param name="entity">The tenant-owned entity.</param>
    /// <param name="tenantProperty">Selects the directly mapped ownership property.</param>
    /// <param name="context">The context instance the model is being built for.</param>
    /// <param name="requiredTenant">Reads the required tenant from a member of the context.</param>
    /// <param name="filterName">The name of the ownership query filter, unique on the entity.</param>
    public static EntityTypeBuilder<TEntity> HasTenantOwnership<TEntity, TContext, TTenant>(
        this EntityTypeBuilder<TEntity> entity,
        Expression<Func<TEntity, TTenant>> tenantProperty,
        TContext context,
        Expression<Func<TContext, TTenant>> requiredTenant,
        string filterName = DefaultFilterName
    )
        where TEntity : class
        where TContext : DbContext
        where TTenant : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requiredTenant);

        Expression contextMember = ReplacingExpressionVisitor.Replace(
            requiredTenant.Parameters[0],
            Expression.Constant(context, typeof(TContext)),
            requiredTenant.Body
        );
        return entity.HasTenantOwnership(
            tenantProperty,
            Expression.Lambda<Func<TTenant>>(contextMember),
            filterName
        );
    }

    // The registered capability's guard. It checks the model's ownership once and validates the
    // detected tenant-owned writes against the operation tenant, which it reads from the context
    // member each entity's ownership filter compares; it does not fill values, query stored
    // ownership, save, commit or retry.
    internal static void ValidateTenantChanges(this DbContext context)
    {
        var ownerships = TenantOwnershipMetadata.ValidateModel(context.Model);
        Dictionary<MemberInfo, object>? tenants = null;
        foreach (EntityEntry entry in context.ChangeTracker.Entries())
        {
            if (
                entry.State
                is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)
            )
            {
                continue;
            }
            if (!ownerships.TryGetValue(entry.Metadata, out var ownership))
                continue;

            IProperty property = ownership.Property;
            // Each member is read once per save, and only for a tenant-owned write.
            tenants ??= [];
            if (!tenants.TryGetValue(ownership.TenantMember, out object? tenant))
            {
                tenant = TenantOwnershipMetadata.ReadTenant(ownership, context, entry.Metadata)
                    ?? throw TenantOwnershipMetadata.Invalid(
                        entry.Metadata,
                        property.Name,
                        "The required operation tenant is null."
                    );
                tenants.Add(ownership.TenantMember, tenant);
            }

            PropertyEntry owner = entry.Property(property);
            object? current = owner.CurrentValue;
            object? original = owner.OriginalValue;
            if (current is null || (entry.State != EntityState.Added && original is null))
            {
                throw Failure(TenantOwnershipFailure.MissingOwner, "Supply the owner explicitly.");
            }
            if (
                entry.State != EntityState.Added
                && !property.GetValueComparer().Equals(current, original)
            )
            {
                throw Failure(
                    TenantOwnershipFailure.OwnershipChanged,
                    "Ordinary writes cannot change ownership."
                );
            }
            if (
                !property.GetValueComparer().Equals(current, tenant)
                || (
                    entry.State != EntityState.Added
                    && !property.GetValueComparer().Equals(original, tenant)
                )
            )
            {
                throw Failure(
                    TenantOwnershipFailure.ForeignOwner,
                    "The entry does not belong to the operation tenant."
                );
            }

            TenantOwnershipException Failure(TenantOwnershipFailure reason, string detail) =>
                new(reason, entry.Metadata.Name, property.Name, detail);
        }
    }
}
