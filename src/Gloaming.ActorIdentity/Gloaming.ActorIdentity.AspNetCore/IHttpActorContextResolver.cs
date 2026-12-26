using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Maps an authenticated principal to the application's actor context.</summary>
public interface IHttpActorContextResolver
{
    /// <summary>Resolves the actor context of the request's authenticated principal.</summary>
    /// <remarks>
    /// It is called only for an authenticated principal. Do not replace or modify
    /// <c>HttpContext.User</c>: a replaced principal fails the request, but a modification is not
    /// detected. Return an identified actor, with the initiator if the application knows one;
    /// returning null or the anonymous actor fails the request with
    /// <see cref="HttpActorResolutionException"/>. The host chooses the failure response and owns
    /// the request scope.
    /// </remarks>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">Cancelled when the request is aborted.</param>
    /// <returns>The actor context, or null when the principal cannot be mapped.</returns>
    ValueTask<ActorContext?> ResolveAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken
    );
}
