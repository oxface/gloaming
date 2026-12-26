namespace Gloaming.Tenancy;

/// <summary>Checks that a tenant context has a tenant.</summary>
/// <remarks>The check establishes neither membership nor permission on a resource.</remarks>
public static class TenantContextRequirements
{
    /// <summary>Returns the context's tenant, and throws when the context is tenantless.</summary>
    /// <param name="context">The operation's tenant context.</param>
    /// <returns>The tenant.</returns>
    /// <exception cref="TenantRequiredException">The context is tenantless.</exception>
    public static TenantId RequireTenant(this TenantContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Tenant ?? throw new TenantRequiredException();
    }
}
