using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Establishes actor context after native policy authentication and before authorization.</summary>
public sealed class ActorContextPolicyEvaluator : IPolicyEvaluator
{
    private readonly IPolicyEvaluator _inner;
    private readonly IHttpActorContextResolver _resolver;
    private readonly IActorContextInitializer _initializer;

    /// <summary>Wraps the native evaluator.</summary>
    /// <param name="inner">The native policy evaluator this evaluator delegates to.</param>
    /// <param name="resolver">Maps an authenticated principal to its actor context.</param>
    /// <param name="initializer">Publishes the established actor context, resolved or anonymous, for the request's operation.</param>
    public ActorContextPolicyEvaluator(
        IPolicyEvaluator inner,
        IHttpActorContextResolver resolver,
        IActorContextInitializer initializer
    )
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(initializer);

        _inner = inner;
        _resolver = resolver;
        _initializer = initializer;
    }

    /// <summary>Delegates native authentication and establishes the canonical actor before authorization handlers run.</summary>
    public async Task<AuthenticateResult> AuthenticateAsync(
        AuthorizationPolicy policy,
        HttpContext context
    )
    {
        AuthenticateResult result = await _inner.AuthenticateAsync(policy, context);
        await HttpActorContextEstablishment.EnsureInitializedAsync(
            context,
            _resolver,
            _initializer
        );
        return result;
    }

    /// <summary>Preserves native policy authorization outcomes using the already established operation actor.</summary>
    public Task<PolicyAuthorizationResult> AuthorizeAsync(
        AuthorizationPolicy policy,
        AuthenticateResult authenticationResult,
        HttpContext context,
        object? resource
    ) => _inner.AuthorizeAsync(policy, authenticationResult, context, resource);
}
