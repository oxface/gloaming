using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Completes actor establishment for requests where no policy invoked the evaluator.</summary>
public sealed class ActorContextMiddleware
{
    private readonly RequestDelegate _next;

    /// <summary>Adds the middleware before the next one.</summary>
    /// <param name="next">The next middleware in the pipeline.</param>
    public ActorContextMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);

        _next = next;
    }

    /// <summary>Completes actor context on requests not already initialized by native policy evaluation, then invokes the next middleware.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        // The resolver and holder come from the request scope only when establishment needs them.
        await HttpActorContextEstablishment.EnsureInitializedAsync(
            context,
            resolver: null,
            initializer: null
        );
        await _next(context);
    }
}
