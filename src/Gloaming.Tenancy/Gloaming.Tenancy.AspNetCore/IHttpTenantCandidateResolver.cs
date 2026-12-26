using Microsoft.AspNetCore.Http;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Looks up the tenant of an unverified candidate and decides whether the request may
/// work in it.</summary>
public interface IHttpTenantCandidateResolver
{
    /// <summary>Resolves the tenant context of a request from its candidate.</summary>
    /// <remarks>
    /// A null candidate means that the request named none, which is not by itself a failure. Return
    /// a tenantless context only deliberately; an endpoint that requires a tenant then fails with
    /// <c>TenantRequiredException</c>. A null result fails the request even where tenantless work
    /// is allowed. Do not replace or modify the request principal, and do not change routing. A
    /// replaced principal fails the request, but a modification of it is not detected.
    /// </remarks>
    /// <param name="candidate">The unverified candidate, or null.</param>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">Cancelled when the request is aborted.</param>
    /// <returns>The tenant context, or null when resolution fails.</returns>
    ValueTask<TenantContext?> ResolveAsync(
        string? candidate,
        HttpContext httpContext,
        CancellationToken cancellationToken
    );
}
