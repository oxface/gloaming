# Gloaming.ActorIdentity.AspNetCore

Sets the actor of an ASP.NET Core request from its authenticated user, through a mapping that you write,
before authorization handlers run.

## When to use it

- Your ASP.NET Core application reads the actor through
  [`Gloaming.ActorIdentity`](../Gloaming.ActorIdentity/README.md), in endpoints or in authorization
  handlers.
- You have a rule that maps an authenticated user to an actor of your application.

ASP.NET Core authenticates and authorizes as before. This package only maps the result.

## Install

```bash
dotnet add package Gloaming.ActorIdentity.AspNetCore
```

It brings `Gloaming.ActorIdentity`, uses the ASP.NET Core shared framework and references nothing else.

## Example

Register authentication and authorization as usual, then:

```csharp
services.AddHttpActorContext<ApplicationActorResolver>();

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseHttpActorContext();

internal sealed class ApplicationActorResolver(UserDirectory users) : IHttpActorContextResolver
{
    public async ValueTask<ActorContext?> ResolveAsync(
        HttpContext httpContext, CancellationToken cancellationToken)
    {
        string? userId = await users.FindAsync(httpContext.User, cancellationToken);
        return userId is null ? null : new ActorContext(Actor.Human(new ActorId(userId)));
    }
}
```

## Guides

- [Which actor a request gets](#which-actor-a-request-gets) and [your obligations](#your-obligations).
- [One claim of your own session](#one-claim-of-your-own-session): a complete resolver for a session that
  holds your user ID.
- [Error pages that run the pipeline again](#error-pages-that-run-the-pipeline-again).
- [Your own policy evaluator](#your-own-policy-evaluator).
- [Wholesale Api](../../../samples/Wholesale/Api/README.md): cookie and OIDC authentication, a user
  directory and a response for users that it can't map.

## How it works

The package sets the actor in two places, because neither reaches every request in time:

- `ActorContextPolicyEvaluator` wraps ASP.NET Core's policy evaluator. It sets the actor after the
  evaluator authenticated the schemes of the endpoint's policy and before authorization handlers run. An
  actor mapped earlier could come from another scheme than the policy's.
- The middleware that `UseHttpActorContext()` adds sets the actor of requests that no policy covers.

Your resolver runs in whichever comes first, and the other reuses its result. Neither place changes the
results of authentication and authorization, and the package registers no authentication scheme or policy.

An endpoint with `ShortCircuit()` runs inside routing, before both, so neither sets an actor for it, and reading
one fails. Only as an error page in the same scope can it find the actor of the
[first pass](#error-pages-that-run-the-pipeline-again).

## Which actor a request gets

| The user of the request | What happens |
| --- | --- |
| Not authenticated | The actor is `Actor.Anonymous`, and the resolver is not called. Authorization decides about access, so a policy that permits anonymous users sees this actor. |
| Authenticated, and the resolver returns a human or system actor | That actor, with its initiator, is set in the request's scope, also on an endpoint with `AllowAnonymous()`. |
| Authenticated, and the resolver returns null or the anonymous actor | `HttpActorResolutionException`. No authorization handler and no endpoint runs. Choose the response yourself. |
| The resolver throws | The exception propagates unchanged, without a retry, and no actor is set. |
| The request is aborted before the resolver runs, or by the time it returns | `OperationCanceledException`, and no actor is set. What the resolver throws itself propagates unchanged, also after the abort. An abort after that doesn't clear the actor. |
| The resolver replaces `HttpContext.User` | `InvalidOperationException`, and no actor is set. |
| `HttpContext.User` was replaced after the actor was set, in the same scope | `InvalidOperationException` when the policy evaluator or the middleware runs next, instead of keeping an actor that may no longer fit. |

Mapping a user grants no permission.

## One claim of your own session

When your application itself put its user ID into its session, the resolver needs no lookup. This one reads a
claim named `user_id` and uses `UserId` and `ToActor` from
[Your own ID type](../Gloaming.ActorIdentity/README.md#your-own-id-type):

```csharp
internal sealed class SessionActorResolver : IHttpActorContextResolver
{
    public ValueTask<ActorContext?> ResolveAsync(
        HttpContext httpContext, CancellationToken cancellationToken)
    {
        ClaimsIdentity[] identities =
            [.. httpContext.User.Identities.Where(identity => identity.IsAuthenticated)];
        Claim[] claims = identities.Length == 1 ? [.. identities[0].FindAll("user_id")] : [];
        ActorContext? actor =
            claims.Length == 1 && Guid.TryParseExact(claims[0].Value, "D", out Guid id)
                ? new ActorContext(new UserId(id).ToActor())
                : null;
        return ValueTask.FromResult(actor);
    }
}
```

Register it with `services.AddHttpActorContext<SessionActorResolver>()`.

- **Use it only for a claim that your application put into its session.** A provider's `sub` is unique only
  together with its issuer, so it needs a lookup of both, as
  [Wholesale](../../../samples/Wholesale/Api/HttpIntegration/ApplicationActorResolver.cs) does.
- **It returns null,** which ends in `HttpActorResolutionException`, for a missing, empty, blank or repeated
  claim, for a claim that `Guid` does not read in the `D` format and for several authenticated identities.
  [Your own ID type](../Gloaming.ActorIdentity/README.md#your-own-id-type) names what that format reads beyond
  the text that you write.
- **It takes the one authenticated identity, whatever scheme made it.** If another scheme's identity can carry
  this claim, give your session's identity an `AuthenticationType` of its own and check it. It is not the
  scheme's name: identities from JWT bearer and OpenID Connect tokens have the same one by default.
- **A request without an authenticated identity never reaches it** and gets `Actor.Anonymous`. A claim on an
  identity that is not authenticated counts for nothing.
- **Look for the claim type that the principal has.** With their default `MapInboundClaims = true`, the JWT
  bearer and OpenID Connect handlers rename some claim types of a token, `sub` to `ClaimTypes.NameIdentifier`.

## Your obligations

- Validate the external identity, and decide what a user with several authenticated identities maps to.
- **Don't modify the principal in place** and don't authenticate again after the actor is set. The check right
  after your resolver is over by then. The next one comes only when the policy evaluator or the middleware runs
  again in the same scope. Both compare the object by reference, so they find another object and no changed
  claims.
- Don't initialize the scope's actor elsewhere in the request. The package's own initialization then
  throws `InvalidOperationException`.
- Finish anything that authenticates before you read the actor.

## Registration

Call `AddHttpActorContext<TResolver>()` and `UseHttpActorContext()` once each. The first registers:

- the holder of the scope's actor, through
  [`AddActorContext()`](../Gloaming.ActorIdentity/README.md#the-holder-of-a-scope);
- your resolver, scoped. When an `IHttpActorContextResolver` is already registered, the call throws
  `InvalidOperationException`;
- an `IPolicyEvaluator` around ASP.NET Core's own `PolicyEvaluator`. It takes the place of one that you
  registered before, and does not wrap it.

It calls no `AddAuthorization()`, and `UseHttpActorContext()` adds no authentication or authorization
middleware.

### Your own policy evaluator

To keep an evaluator of your own, wrap it after the call; the last registration wins:

```csharp
services.AddHttpActorContext<ApplicationActorResolver>();
services.AddTransient<IPolicyEvaluator>(provider => new ActorContextPolicyEvaluator(
    new CustomPolicyEvaluator(provider.GetRequiredService<IAuthorizationService>()),
    provider.GetRequiredService<IHttpActorContextResolver>(),
    provider.GetRequiredService<IActorContextInitializer>()));
```

Construct the inner evaluator. Resolving `IPolicyEvaluator` for it would resolve the wrapper itself, again
and again.

## Error pages that run the pipeline again

`UseExceptionHandler()` and `UseStatusCodePagesWithReExecute()`, registered before `UseRouting()`, run
the pipeline a second time for the same request.

**When the first pass set an actor, the request keeps it,** and the resolver is not called again:

- **In the same scope** the principal must still be the object that the first pass saw. When another object
  reaches the policy evaluator or the middleware, the second pass fails with `InvalidOperationException`. That
  can happen after a policy whose schemes replaced `HttpContext.User` in the first pass, when the second
  `UseAuthentication()` sets the principal of the default scheme. When the default scheme authenticates nobody
  and nothing else replaces the principal, it stays, and the pass goes on.
- **In a fresh scope,** with `CreateScopeForErrors` or `createScopeForStatusCodePages`, the scope's holder
  receives the first actor, whoever the user is there. If the endpoint's policy authenticated nobody and
  the error page authenticates the default scheme, the page sees an authenticated `HttpContext.User`
  beside the anonymous actor. Use the same schemes for endpoints and their error pages. The principal
  check starts anew with the principal at the first establishment in that scope, so a replacement before
  that point goes unnoticed. The scope can still construct your resolver, without calling it.

**When the first pass set no actor,** because it failed or never got there, the second pass sets it as for a
new request, and calls the resolver for an authenticated user.

## Not supported

- An OIDC client, a user directory and session management.
- A default claim. Which claim names the user is your resolver's decision.
- What the [core package](../Gloaming.ActorIdentity/README.md#not-supported) leaves out, such as passing the
  actor to workers and messages.
- Reverse proxies, and pipelines that change the claims of a principal in place, which nothing detects. No test
  covers them, so test your own.
