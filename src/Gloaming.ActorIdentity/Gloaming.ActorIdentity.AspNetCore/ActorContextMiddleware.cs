using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Initializes the actor context of requests for which policy evaluation has
/// not.</summary>
public sealed class ActorContextMiddleware
{
    private readonly RequestDelegate _next;

    /// <summary>Creates the middleware.</summary>
    /// <param name="next">The next middleware in the pipeline.</param>
    public ActorContextMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);

        _next = next;
    }

    /// <summary>Initializes the request's actor context if it has none, then calls the next
    /// middleware.</summary>
    /// <param name="context">The request.</param>
    /// <returns>A task that completes when the rest of the pipeline has.</returns>
    /// <exception cref="HttpActorResolutionException">The request's authenticated principal maps to
    /// no identified actor.</exception>
    /// <exception cref="InvalidOperationException">A required registration is missing, the resolver
    /// replaced the request principal, the scope's context was already initialized elsewhere, or
    /// the principal differs from the one for which this scope received the actor.</exception>
    /// <exception cref="OperationCanceledException">The request was aborted.</exception>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        // The resolver and initializer come from the request scope only when establishment needs
        // them.
        await HttpActorContextEstablishment.EnsureInitializedAsync(
            context,
            resolver: null,
            initializer: null
        );
        await _next(context);
    }
}
