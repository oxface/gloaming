namespace Gloaming.Tenancy;

/// <summary>A declared context requirement failed; consumers own failure presentation.</summary>
public sealed class TenantRequiredException : InvalidOperationException
{
    /// <summary>Reports that the operation ran without a selected tenant.</summary>
    public TenantRequiredException()
        : base("The operation requires a selected tenant.") { }
}
