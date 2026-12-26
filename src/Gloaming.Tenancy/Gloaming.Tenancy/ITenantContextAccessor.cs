namespace Gloaming.Tenancy;

/// <summary>Reads the tenant context of an operation scope.</summary>
public interface ITenantContextAccessor
{
    /// <summary>The tenant context of the current operation scope.</summary>
    /// <exception cref="InvalidOperationException">Context has not been established.</exception>
    /// <exception cref="ObjectDisposedException">The owning accessor has been disposed.</exception>
    TenantContext Current { get; }
}
