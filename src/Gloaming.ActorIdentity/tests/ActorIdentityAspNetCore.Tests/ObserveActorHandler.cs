using Microsoft.AspNetCore.Authorization;

namespace Gloaming.ActorIdentity.AspNetCore.Tests;

internal sealed class ObserveActorHandler(
    IActorContextAccessor accessor,
    RequestObservations observations
) : AuthorizationHandler<ObserveActorRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        ObserveActorRequirement requirement
    )
    {
        observations.AuthorizationActors.Enqueue(
            (context.User.FindFirst("sub")?.Value, TestApplication.Snapshot(accessor))
        );
        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
