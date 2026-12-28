using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Initializes the actor context between policy authentication and
/// authorization.</summary>
public sealed class ActorContextPolicyEvaluator : IPolicyEvaluator
{
    private readonly IPolicyEvaluator _inner;
    private readonly IHttpActorContextResolver _resolver;
    private readonly IActorContextInitializer _initializer;

    /// <summary>Wraps a policy evaluator.</summary>
    /// <param name="inner">The evaluator that authenticates and authorizes.</param>
    /// <param name="resolver">Maps an authenticated principal to its actor context.</param>
    /// <param name="initializer">Sets the actor context, resolved or anonymous, of the request's
    /// scope.</param>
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

    /// <summary>Authenticates with the wrapped evaluator and initializes the request's actor
    /// context before authorization handlers run.</summary>
    /// <param name="policy">The authorization policy.</param>
    /// <param name="context">The request.</param>
    /// <returns>The wrapped evaluator's result.</returns>
    /// <exception cref="HttpActorResolutionException">The authenticated principal maps to no
    /// identified actor.</exception>
    /// <exception cref="InvalidOperationException">The resolver replaced the request principal, the
    /// scope's context was already initialized elsewhere, or the principal differs from the one for
    /// which this scope received the actor.</exception>
    /// <exception cref="OperationCanceledException">The request was aborted before the resolver
    /// ran, or by the time it returned.</exception>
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

    /// <summary>Authorizes with the wrapped evaluator and returns its outcome unchanged.</summary>
    /// <param name="policy">The authorization policy.</param>
    /// <param name="authenticationResult">The result of authentication.</param>
    /// <param name="context">The request.</param>
    /// <param name="resource">The resource that the policy protects, or null.</param>
    /// <returns>The wrapped evaluator's result.</returns>
    public Task<PolicyAuthorizationResult> AuthorizeAsync(
        AuthorizationPolicy policy,
        AuthenticateResult authenticationResult,
        HttpContext context,
        object? resource
    ) => _inner.AuthorizeAsync(policy, authenticationResult, context, resource);
}
