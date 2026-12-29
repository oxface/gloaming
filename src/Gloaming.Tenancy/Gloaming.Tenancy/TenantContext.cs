namespace Gloaming.Tenancy;

/// <summary>The tenant that an operation works in, or its deliberate tenantless
/// designation.</summary>
public sealed record TenantContext
{
    private TenantContext(TenantId? tenant) => Tenant = tenant;

    /// <summary>The tenant; null for deliberate tenantless work.</summary>
    public TenantId? Tenant { get; }

    /// <summary>Creates the context of an operation that works in one tenant.</summary>
    /// <remarks>The application decides beforehand that the operation may work in the tenant;
    /// creating the context grants no permission.</remarks>
    /// <param name="tenant">The tenant.</param>
    /// <returns>The tenant context.</returns>
    public static TenantContext ForTenant(TenantId tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);

        return new TenantContext(tenant);
    }

    /// <summary>Creates the context of deliberately tenantless work.</summary>
    /// <remarks>It differs from a scope with no context and grants no unrestricted
    /// access.</remarks>
    /// <returns>The tenantless context.</returns>
    public static TenantContext Tenantless() => new(tenant: null);

    /// <summary>Returns the context's tenant, and throws when the context is tenantless.</summary>
    /// <remarks>The check establishes neither membership nor permission on a resource.</remarks>
    /// <returns>The tenant.</returns>
    /// <exception cref="TenantRequiredException">The context is tenantless.</exception>
    public TenantId RequireTenant() => Tenant ?? throw new TenantRequiredException();
}
