using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore.Tests;

internal sealed class ObservingPolicyEvaluator(
    IAuthorizationService authorization,
    RequestObservations observations
) : PolicyEvaluator(authorization)
{
    public override async Task<AuthenticateResult> AuthenticateAsync(
        AuthorizationPolicy policy,
        HttpContext context
    )
    {
        Interlocked.Increment(ref observations.NativeAuthentications);
        return await base.AuthenticateAsync(policy, context);
    }

    public override Task<PolicyAuthorizationResult> AuthorizeAsync(
        AuthorizationPolicy policy,
        AuthenticateResult authenticationResult,
        HttpContext context,
        object? resource
    )
    {
        Interlocked.Increment(ref observations.NativeAuthorizations);
        return base.AuthorizeAsync(policy, authenticationResult, context, resource);
    }
}
