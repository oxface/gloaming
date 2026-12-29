using Microsoft.AspNetCore.Builder;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Adds HTTP actor establishment to the request pipeline.</summary>
public static class HttpActorContextApplicationBuilderExtensions
{
    /// <summary>Adds the middleware that initializes the actor context of requests without
    /// one.</summary>
    /// <remarks>Place it after <c>UseAuthorization</c> and before endpoints execute. It needs the
    /// registrations of <c>AddHttpActorContext</c>, or equivalent ones of your own.</remarks>
    /// <param name="app">The application's pipeline.</param>
    /// <returns>The same application builder, for chaining.</returns>
    public static IApplicationBuilder UseHttpActorContext(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.UseMiddleware<ActorContextMiddleware>();
    }
}
