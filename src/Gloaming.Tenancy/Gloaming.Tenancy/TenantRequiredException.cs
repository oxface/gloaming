namespace Gloaming.Tenancy;

/// <summary>An operation that requires a tenant ran tenantless.</summary>
/// <remarks>The application decides how to present the failure.</remarks>
public sealed class TenantRequiredException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public TenantRequiredException()
        : base("The operation requires a selected tenant.") { }
}
