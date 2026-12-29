using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Gloaming.Tenancy.AspNetCore.Tests;

internal sealed class FixtureResolver(RequestObservations observations)
    : IHttpTenantContextResolver,
        IHttpTenantCandidateResolver
{
    // Counts constructions, so tests can show when the middleware resolves the resolver.
    internal int Instance { get; } = Interlocked.Increment(ref observations.ResolverInstances);

    public ValueTask<TenantContext?> ResolveAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken
    )
    {
        string? candidate = httpContext.User.FindFirstValue("sub") switch
        {
            "user-a" => "acme",
            "user-b" => "beta",
            _ => null,
        };
        return ResolveAsync(candidate, httpContext, cancellationToken);
    }

    public ValueTask<TenantContext?> ResolveAsync(
        string? candidate,
        HttpContext httpContext,
        CancellationToken cancellationToken
    )
    {
        observations.MappingCalls.AddOrUpdate(httpContext.Request.Path.Value!, 1, (_, count) =>
            count + 1
        );
        observations.Principals.Enqueue(httpContext.User.FindFirstValue("sub"));
        if (observations.Resolve is not null)
            return observations.Resolve(httpContext, cancellationToken);

        return ValueTask.FromResult<TenantContext?>(
            candidate?.ToLowerInvariant() switch
            {
                "acme" => TenantContext.ForTenant(new TenantId("tenant-alpha")),
                "beta" => TenantContext.ForTenant(new TenantId("tenant-beta")),
                null => TenantContext.Tenantless(),
                _ => null,
            }
        );
    }
}
