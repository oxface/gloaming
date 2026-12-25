using Microsoft.AspNetCore.Builder;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Explicit pipeline setup for HTTP tenant establishment.</summary>
public static class HttpTenantContextApplicationBuilderExtensions
{
    /// <summary>Adds tenant establishment after native authorization and any actor completion.</summary>
    public static IApplicationBuilder UseHttpTenantContext(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<TenantContextMiddleware>();
    }
}
