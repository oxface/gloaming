namespace Gloaming.Tenancy;

/// <summary>Sets the tenant context of an operation scope, once.</summary>
public interface ITenantContextInitializer
{
    /// <summary>Sets the scope's tenant context.</summary>
    /// <param name="context">The operation's tenant context.</param>
    /// <exception cref="ArgumentNullException">Context is null.</exception>
    /// <exception cref="InvalidOperationException">Context was already established.</exception>
    /// <exception cref="ObjectDisposedException">The owning accessor has been disposed.</exception>
    void Initialize(TenantContext context);
}
