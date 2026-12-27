using System.Linq.Expressions;
using System.Reflection;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Query;

namespace Gloaming.Tenancy.EntityFrameworkCore;

/// <summary>Declares that an entity's rows belong to a tenant.</summary>
/// <remarks>The declaration adds a query filter. The application sets the owner of new rows and
/// decides who may work in the tenant.</remarks>
public static class TenantOwnershipEntityTypeBuilderExtensions
{
    /// <summary>
    /// The name of the ownership query filter when <c>HasTenantOwnership</c> is given none.
    /// </summary>
    /// <remarks>
    /// Pass it to <c>IgnoreQueryFilters</c> to leave out only the ownership filter of a query.
    /// </remarks>
    public const string DefaultFilterName = "TenantOwnership";

    /// <summary>Declares the property that holds the tenant of each row and adds a query filter on
    /// it.</summary>
    /// <remarks>
    /// <para>The property becomes required, a concurrency token, never generated and saved as set;
    /// nothing fills it. <paramref name="requiredTenant"/> must read a property or field of the
    /// DbContext instance, such as <c>() =&gt; RequiredTenant</c>.</para>
    /// <para>Register the guard with
    /// <see cref="TenantOwnershipServiceCollectionExtensions.AddTenantOwnershipSaveGuard{TContext}"/>.
    /// Without it, a save throws <see cref="InvalidOperationException"/> where another registration
    /// installed the save coordinator, and is not checked where none did.</para>
    /// </remarks>
    /// <typeparam name="TEntity">The tenant-owned entity type.</typeparam>
    /// <typeparam name="TTenant">The type of the tenant key.</typeparam>
    /// <param name="entity">The tenant-owned entity.</param>
    /// <param name="tenantProperty">Selects the directly mapped ownership property.</param>
    /// <param name="requiredTenant">Reads the required tenant from a member of the context.</param>
    /// <param name="filterName">The name of the ownership query filter, unique on the entity.</param>
    /// <returns><paramref name="entity"/>, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="filterName"/> is blank.</exception>
    /// <exception cref="TenantOwnershipException">The property is not a directly mapped CLR
    /// property, the entity's mapping is not one that
    /// <see cref="TenantOwnershipEntityTypeExtensions.SupportsTenantOwnership"/> accepts, the key
    /// expression reads no member of the context, the ownership or the filter name is already
    /// declared, or the property has a value converter or a provider type.</exception>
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
        entity.Metadata.Model.HasSaveCapability(
            TenantOwnershipMetadata.CapabilityKey,
            nameof(TenantOwnershipServiceCollectionExtensions.AddTenantOwnershipSaveGuard)
        );
        entity.HasAnnotation(TenantOwnershipMetadata.PropertyAnnotation, member.Name);
        entity.HasAnnotation(TenantOwnershipMetadata.FilterAnnotation, filterName);
        return entity;
    }

    /// <summary>Declares tenant ownership where the model is built outside the context's own
    /// <c>OnModelCreating</c>.</summary>
    /// <remarks>
    /// <para>Use it, for example, in an <c>IModelCustomizer</c>. The key expression reads a
    /// property or field of its context parameter, such as <c>context =&gt;
    /// context.RequiredTenant</c>. Everything else is as for
    /// <see cref="HasTenantOwnership{TEntity, TTenant}(EntityTypeBuilder{TEntity}, Expression{Func{TEntity, TTenant}}, Expression{Func{TTenant}}, string)"/>.</para>
    /// <para>The filter reads the member from the querying context, which must be a
    /// <typeparamref name="TContext"/>, exactly as with a key expression in <c>OnModelCreating</c>.
    /// It doesn't keep <paramref name="context"/>, the instance whose model is being built, so a
    /// cached model never reads the first context's tenant. Other key expressions, such as a
    /// captured value or a chained or computed member, are refused.</para>
    /// </remarks>
    /// <typeparam name="TEntity">The tenant-owned entity type.</typeparam>
    /// <typeparam name="TContext">The context type whose member the filter reads.</typeparam>
    /// <typeparam name="TTenant">The type of the tenant key.</typeparam>
    /// <param name="entity">The tenant-owned entity.</param>
    /// <param name="tenantProperty">Selects the directly mapped ownership property.</param>
    /// <param name="context">The context instance the model is being built for.</param>
    /// <param name="requiredTenant">Reads the required tenant from a member of the context.</param>
    /// <param name="filterName">The name of the ownership query filter, unique on the entity.</param>
    /// <returns><paramref name="entity"/>, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="filterName"/> is blank.</exception>
    /// <exception cref="TenantOwnershipException">The declaration breaks a rule of the other
    /// overload.</exception>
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
}
