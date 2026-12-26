using Microsoft.AspNetCore.Http;

namespace Gloaming.Tenancy.AspNetCore;

internal sealed class CandidateContextResolver<TResolver>(
    TResolver resolver,
    Func<HttpContext, string?> select
) : IHttpTenantContextResolver
    where TResolver : class, IHttpTenantCandidateResolver
{
    public ValueTask<TenantContext?> ResolveAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken
    ) => resolver.ResolveAsync(select(httpContext), httpContext, cancellationToken);
}
