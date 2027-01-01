using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy;

/// <summary>Makes scope factories whose scopes start with a tenant context.</summary>
public static class TenantContextServiceScopeFactoryExtensions
{
    /// <summary>Wraps a scope factory so that each scope it creates starts with the given tenant
    /// context.</summary>
    /// <remarks>
    /// <para>For an operation that takes an <see cref="IServiceScopeFactory"/> and creates its own
    /// scopes. The application decides beforehand that the operation may work in the tenant.</para>
    /// <para>Each scope's <see cref="ITenantContextInitializer"/>, which
    /// <see cref="TenantContextServiceCollectionExtensions.AddTenantContext"/> registers, gets the
    /// context before <see cref="IServiceScopeFactory.CreateScope"/> returns. When that fails, the
    /// scope is disposed synchronously and the failure is thrown; when disposing fails too, an
    /// <see cref="AggregateException"/> has both failures, in that order.</para>
    /// <para>A scope factory that is resolved inside such a scope is the container's own: its scopes
    /// start without a context.</para>
    /// </remarks>
    /// <param name="scopes">The factory that creates the scopes.</param>
    /// <param name="context">The tenant context of every scope.</param>
    /// <returns>A new factory; <paramref name="scopes"/> is unchanged.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scopes"/> or
    /// <paramref name="context"/> is null.</exception>
    public static IServiceScopeFactory ForTenantContext(
        this IServiceScopeFactory scopes,
        TenantContext context
    )
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(context);

        return new TenantContextScopeFactory(scopes, context);
    }
}
