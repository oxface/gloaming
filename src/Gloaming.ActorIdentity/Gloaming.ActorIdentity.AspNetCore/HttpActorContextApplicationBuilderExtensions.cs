using Microsoft.AspNetCore.Builder;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Explicit pipeline setup for HTTP actor establishment.</summary>
public static class HttpActorContextApplicationBuilderExtensions
{
    /// <summary>
    /// Completes actor establishment after UseAuthorization and before endpoints execute.
    /// Requires AddHttpActorContext or equivalent explicit service registration.
    /// </summary>
    public static IApplicationBuilder UseHttpActorContext(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<ActorContextMiddleware>();
    }
}
