using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Completes actor establishment for requests where no policy invoked the evaluator.</summary>
/// <param name="next">The next middleware in the pipeline.</param>
public sealed class ActorContextMiddleware(RequestDelegate next)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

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
