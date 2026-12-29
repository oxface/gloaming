using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ActorIdentity.AspNetCore;

internal static class HttpActorContextEstablishment
{
    // A null resolver or initializer is resolved from the request scope only when needed.
    internal static async ValueTask EnsureInitializedAsync(
        HttpContext context,
        IHttpActorContextResolver? resolver,
        IActorContextInitializer? initializer
    )
    {
        CancellationToken cancellation = context.RequestAborted;
        cancellation.ThrowIfCancellationRequested();

        ClaimsPrincipal principal = context.User;
        if (context.Features.Get<EstablishedActor>() is { } established)
        {
            initializer ??= context.RequestServices.GetRequiredService<IActorContextInitializer>();
            if (established.Scopes.TryGetValue(initializer, out ClaimsPrincipal? seen))
            {
                if (!ReferenceEquals(seen, principal))
                    throw new InvalidOperationException(
                        "An established actor cannot be reused with a different request principal."
                    );

                return;
            }

            // Re-execution for an error or status code page can run in a fresh scope
            // (CreateScopeForErrors, createScopeForStatusCodePages), whose accessor is empty.
            // Publish the first pass's actor without resolving again. This pass's principal can be
            // a new object, or another user under other schemes, so this scope's check starts from
            // it.
            initializer.Initialize(established.Actor);
            established.Scopes.Add(initializer, principal);
            return;
        }

        bool authenticated = principal.Identities.Any(identity => identity.IsAuthenticated);
        ActorContext? actor = authenticated
            ? await (
                resolver ?? context.RequestServices.GetRequiredService<IHttpActorContextResolver>()
            ).ResolveAsync(context, cancellation)
            : new ActorContext(Actor.Anonymous);
        cancellation.ThrowIfCancellationRequested();
        if (actor is null || (authenticated && actor.Actor.Kind == ActorKind.Anonymous))
            throw new HttpActorResolutionException(
                "The authenticated principal could not be mapped to an identified application actor."
            );
        if (!ReferenceEquals(context.User, principal))
            throw new InvalidOperationException(
                "Actor resolution must not replace the request principal."
            );

        initializer ??= context.RequestServices.GetRequiredService<IActorContextInitializer>();
        initializer.Initialize(actor);
        var record = new EstablishedActor(actor);
        record.Scopes.Add(initializer, principal);
        context.Features.Set(record);
    }

    private sealed class EstablishedActor(ActorContext actor)
    {
        internal ActorContext Actor { get; } = actor;

        // Every initializer that received the actor, with the principal its scope presented.
        // Leaving a fresh error scope returns to a scope that already holds the actor.
        internal Dictionary<IActorContextInitializer, ClaimsPrincipal> Scopes { get; } =
            new(ReferenceEqualityComparer.Instance);
    }
}
