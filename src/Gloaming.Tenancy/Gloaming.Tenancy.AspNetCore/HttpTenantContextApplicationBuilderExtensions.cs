using Microsoft.AspNetCore.Builder;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Adds HTTP tenant establishment to the request pipeline.</summary>
public static class HttpTenantContextApplicationBuilderExtensions
{
    /// <summary>Adds the middleware that establishes each request's tenant context.</summary>
    /// <remarks>Place it after <c>UseRouting</c>, <c>UseAuthentication</c>,
    /// <c>UseAuthorization</c>, any actor middleware and any middleware that re-executes the
    /// pipeline. Building the pipeline fails without the registrations of
    /// <c>AddHttpTenantContext</c> or a tenancy preset.</remarks>
    /// <param name="app">The application's pipeline.</param>
    /// <returns>The same application builder, for chaining.</returns>
    public static IApplicationBuilder UseHttpTenantContext(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.UseMiddleware<TenantContextMiddleware>();
    }
}
