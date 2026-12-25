using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Selects consumer-owned tables for optional tenant row security.
/// <see cref="TenantRls"/> deploys and verifies the declared policies.</summary>
public static class TenantRlsEntityTypeBuilderExtensions
{
    /// <summary>Selects automatic transaction-local context for an explicitly tenant-owned table:
    /// a <c>string</c> on <c>text</c>/<c>varchar</c> or a <c>Guid</c> on <c>uuid</c>, under the
    /// setting that <see cref="TenantRlsModelBuilderExtensions.HasRlsSetting"/> declares. Deploy its
    /// policy with <see cref="TenantRls.ApplyAsync"/>.</summary>
    /// <param name="entity">The tenant-owned entity.</param>
    /// <param name="exemptRoles">Optional roles whose separate <c>gloaming_tenant_exempt</c>
    /// policy lets a tenantless lane read and write every row: unquoted lowercase PostgreSQL role
    /// names, each listed once. <c>public</c>, <c>none</c> and <c>pg_</c> roles are refused. The
    /// deployed-policy verifier then expects that policy and fails when the runtime login is a
    /// member of any of these roles. Null or empty declares no exempt policy.</param>
    public static EntityTypeBuilder<TEntity> HasRls<TEntity>(
        this EntityTypeBuilder<TEntity> entity,
        IReadOnlyCollection<string>? exemptRoles = null
    )
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        string[] roles = TenantRlsModelBuilderExtensions.ValidateExemptRoles(
            exemptRoles ?? [],
            nameof(exemptRoles)
        );
        TenantRlsModelBuilderExtensions.ValidateOwnership(entity.Metadata);
        Select(entity, roles);
        return entity;
    }

    /// <summary>Selects a table that only its deployed policy scopes, by a <c>string</c> property on
    /// <c>text</c>/<c>varchar</c> or a <c>Guid</c> property on <c>uuid</c>; either may be nullable,
    /// and NULL rows are invisible. Use it on entities another package configures, such as audit
    /// history, without <c>HasTenantOwnership</c>. Like
    /// <see cref="HasRls{TEntity}(EntityTypeBuilder{TEntity}, IReadOnlyCollection{string})"/>, it
    /// uses the setting that <see cref="TenantRlsModelBuilderExtensions.HasRlsSetting"/> declares and
    /// selects runtime setup. Deploy its policy with <see cref="TenantRls.ApplyAsync"/>.</summary>
    /// <param name="entity">The entity whose table the policy scopes.</param>
    /// <param name="propertyName">The mapped policy property.</param>
    /// <param name="exemptRoles">Optional roles of a tenantless lane, as for
    /// <see cref="HasRls{TEntity}(EntityTypeBuilder{TEntity}, IReadOnlyCollection{string})"/>.</param>
    public static EntityTypeBuilder HasRlsPolicy(
        this EntityTypeBuilder entity,
        string propertyName,
        IReadOnlyCollection<string>? exemptRoles = null
    )
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        string[] roles = TenantRlsModelBuilderExtensions.ValidateExemptRoles(
            exemptRoles ?? [],
            nameof(exemptRoles)
        );
        TenantRlsModelBuilderExtensions.ValidatePolicyProperty(entity.Metadata, propertyName);
        Select(entity, roles);
        entity.HasAnnotation(
            TenantRlsModelBuilderExtensions.PolicyPropertyAnnotation,
            propertyName
        );
        return entity;
    }

    private static void Select(EntityTypeBuilder entity, string[] exemptRoles)
    {
        if (
            entity.Metadata.FindAnnotation(TenantRlsModelBuilderExtensions.SelectedAnnotation)
            is not null
        )
            throw new InvalidOperationException("RLS is already declared for this entity.");

        entity.HasAnnotation(TenantRlsModelBuilderExtensions.SelectedAnnotation, true);
        if (exemptRoles.Length > 0)
            entity.HasAnnotation(
                TenantRlsModelBuilderExtensions.ExemptRolesAnnotation,
                exemptRoles
            );

        entity.Metadata.Model.HasSaveCapability(
            TenantRlsModelBuilderExtensions.CapabilityKey,
            nameof(PostgresTenantRlsServiceCollectionExtensions.AddPostgresTenantRls)
        );
    }
}
