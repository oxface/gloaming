using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Tenancy.EntityFrameworkCore;

/// <summary>Reads an entity's tenant ownership and whether its mapping supports one.</summary>
public static class TenantOwnershipEntityTypeExtensions
{
    /// <summary>Returns the property that holds the entity's tenant, as declared with
    /// <c>HasTenantOwnership</c>.</summary>
    /// <remarks>Its CLR type is the type of the tenant key. PostgreSQL row security uses it to find
    /// the owner column.</remarks>
    /// <param name="entity">The entity type to read.</param>
    /// <returns>The property, or null when the entity declares no ownership.</returns>
    public static IReadOnlyProperty? FindTenantOwnershipProperty(this IReadOnlyEntityType entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        return
            entity.FindAnnotation(TenantOwnershipMetadata.PropertyAnnotation)?.Value is string name
            ? entity.FindProperty(name)
            : null;
    }

    /// <summary>Reports whether the entity's mapping has a shape that tenant ownership
    /// supports.</summary>
    /// <remarks>
    /// <para>The shape is an ordinary, unshared single-table entity. It excludes view mappings,
    /// inheritance, owned entities and their owners, entity splitting, other entity types on the
    /// same table, and complex values that are neither mapped to JSON nor stored as columns of the
    /// entity's table.</para>
    /// <para>
    /// <see cref="TenantOwnershipEntityTypeBuilderExtensions.HasTenantOwnership{TEntity, TTenant}"/>
    /// and the save guard apply this rule. PostgreSQL row security applies it to every table it
    /// protects, with or without an ownership declaration, so that both accept the same tables. The
    /// result describes the current mapping; call it again on the completed model.
    /// </para>
    /// </remarks>
    /// <param name="entity">The entity type to read.</param>
    /// <returns><see langword="true"/> when the mapping is supported.</returns>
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
}
