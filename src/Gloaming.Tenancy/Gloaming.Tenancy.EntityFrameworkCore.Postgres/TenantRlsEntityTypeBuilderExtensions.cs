using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Selects the tables that PostgreSQL tenant row security protects.</summary>
/// <remarks><see cref="TenantRls"/> deploys and verifies the policies.</remarks>
public static class TenantRlsEntityTypeBuilderExtensions
{
    /// <summary>Selects the table of a tenant-owned entity for row security.</summary>
    /// <remarks>
    /// <para>The ownership property must be a <c>string</c> on <c>text</c>/<c>varchar</c> or a
    /// <c>Guid</c> on <c>uuid</c>. The policy reads the setting that
    /// <see cref="TenantRlsModelBuilderExtensions.HasRlsSetting"/> declares, and
    /// <see cref="TenantRls.ApplyAsync"/> deploys it.</para>
    /// <para>Call it after <c>HasTenantOwnership</c>. The setting and the column type are not
    /// checked while the model is built but at its first use: for example by the first transaction
    /// that EF begins or adopts, by the first connection that EF opens with
    /// <see cref="RlsScope.TransactionOrConnection"/>, or by
    /// <see cref="TenantRls.CreateApplySql"/>.</para>
    /// </remarks>
    /// <typeparam name="TEntity">The tenant-owned entity type.</typeparam>
    /// <param name="entity">The tenant-owned entity.</param>
    /// <param name="exemptRoles">Optional roles whose separate <c>gloaming_tenant_exempt</c> policy
    /// lets a tenantless lane read and write every row: unquoted lowercase PostgreSQL role names,
    /// each listed once. <c>public</c>, <c>none</c> and <c>pg_</c> roles are refused. The
    /// deployed-policy verifier then expects that policy and fails when the runtime login is a
    /// member of any of these roles. Null or empty declares no exempt policy.</param>
    /// <returns><paramref name="entity"/>, for chaining.</returns>
    /// <exception cref="ArgumentException">An exempt role is not such a name or is listed
    /// twice.</exception>
    /// <exception cref="InvalidOperationException">The entity declares no supported tenant
    /// ownership, or row security is already declared for it.</exception>
    public static EntityTypeBuilder<TEntity> HasRls<TEntity>(
        this EntityTypeBuilder<TEntity> entity,
        IReadOnlyCollection<string>? exemptRoles = null
    )
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);

        string[] roles = TenantRlsMetadata.ValidateExemptRoles(
            exemptRoles ?? [],
            nameof(exemptRoles)
        );
        TenantRlsMetadata.ValidateOwnership(entity.Metadata);

        Select(entity, roles);
        return entity;
    }

    /// <summary>Selects a table that only its deployed policy scopes to the tenant, by a named
    /// property.</summary>
    /// <remarks>
    /// <para>Use it on entities that another package configures, such as audit history, without
    /// <c>HasTenantOwnership</c>. The property must be a <c>string</c> on
    /// <c>text</c>/<c>varchar</c> or a <c>Guid</c> on <c>uuid</c>; either may be nullable, and a
    /// row with NULL matches no tenant.</para>
    /// <para>Like
    /// <see cref="HasRls{TEntity}(EntityTypeBuilder{TEntity}, IReadOnlyCollection{string})"/>, it
    /// uses the setting that <see cref="TenantRlsModelBuilderExtensions.HasRlsSetting"/> declares
    /// and the context's tenant setup, and <see cref="TenantRls.ApplyAsync"/> deploys the
    /// policy.</para>
    /// <para>Where the tenant setup is installed, a save throws
    /// <see cref="InvalidOperationException"/> before it sends a statement when an added or changed
    /// row contains another value of the property than the current <see cref="TenantId.Value"/>. A
    /// value that the database supplies, a deleted row and a write that skips the change tracker are
    /// not compared. A read for another value returns nothing.</para>
    /// </remarks>
    /// <param name="entity">The entity whose table the policy scopes.</param>
    /// <param name="propertyName">The mapped policy property.</param>
    /// <param name="exemptRoles">Optional roles of a tenantless lane, as for
    /// <see cref="HasRls{TEntity}(EntityTypeBuilder{TEntity}, IReadOnlyCollection{string})"/>.</param>
    /// <returns><paramref name="entity"/>, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="propertyName"/> is blank, or an exempt
    /// role is not a valid name or is listed twice.</exception>
    /// <exception cref="InvalidOperationException">The property or the entity's mapping is not
    /// supported, or row security is already declared for the entity.</exception>
    public static EntityTypeBuilder HasRlsPolicy(
        this EntityTypeBuilder entity,
        string propertyName,
        IReadOnlyCollection<string>? exemptRoles = null
    )
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);

        string[] roles = TenantRlsMetadata.ValidateExemptRoles(
            exemptRoles ?? [],
            nameof(exemptRoles)
        );
        TenantRlsMetadata.ValidatePolicyProperty(entity.Metadata, propertyName);

        Select(entity, roles);
        entity.HasAnnotation(TenantRlsMetadata.PolicyPropertyAnnotation, propertyName);
        return entity;
    }

    private static void Select(EntityTypeBuilder entity, string[] exemptRoles)
    {
        if (entity.Metadata.FindAnnotation(TenantRlsMetadata.SelectedAnnotation) is not null)
            throw new InvalidOperationException("RLS is already declared for this entity.");

        entity.HasAnnotation(TenantRlsMetadata.SelectedAnnotation, true);
        if (exemptRoles.Length > 0)
            entity.HasAnnotation(TenantRlsMetadata.ExemptRolesAnnotation, exemptRoles);

        entity.Metadata.Model.SetSaveCapability(
            TenantRlsMetadata.CapabilityKey,
            nameof(PostgresTenantRlsServiceCollectionExtensions.AddPostgresTenantRls)
        );
    }
}
