using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore.Tests;

internal sealed class FixtureResolver(RequestObservations observations) : IHttpActorContextResolver
{
    // Counts constructions, so tests can show when the middleware resolves the resolver.
    internal int Instance { get; } = Interlocked.Increment(ref observations.ResolverInstances);

    public async ValueTask<ActorContext?> ResolveAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken
    )
    {
        observations.MappingCalls.AddOrUpdate(httpContext.Request.Path.Value!, 1, (_, count) =>
            count + 1
        );
        if (observations.Resolve is not null)
            return await observations.Resolve(httpContext, cancellationToken);

        if (httpContext.User.FindFirst("sub")?.Value == "deferred")
        {
            observations.ResolverEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return httpContext.User.FindFirst("sub")?.Value switch
        {
            "external-alpha" => new ActorContext(Actor.Human(new ActorId("application-alpha"))),
            "external-beta" => new ActorContext(Actor.Human(new ActorId("application-beta"))),
            "workflow" => new ActorContext(
                Actor.System(new ActorId("maintenance")),
                Actor.Human(new ActorId("initiating-user"))
            ),
            "anonymous-output" => new ActorContext(Actor.Anonymous),
            _ => null,
        };
    }
}
