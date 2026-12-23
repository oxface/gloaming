# Actor identity in ASP.NET Core

An optional adapter for [ActorIdentity](../Gloaming.ActorIdentity/README.md), using the
native `Microsoft.AspNetCore.App` framework. It requires no Tenancy, EF, OIDC package,
sample Access, transport or Aspire dependency. The foundation core remains package-free.

## Interface and explicit setup

- `IHttpActorContextResolver`: consumer mapping from the effective authenticated principal
  into `ActorContext`, with `RequestAborted` cancellation. Null or an anonymous result for
  an authenticated principal produces `HttpActorResolutionException`.
- `ActorContextPolicyEvaluator`: explicitly wraps a consumer-selected `IPolicyEvaluator`.
  It establishes after the inner evaluator authenticates the policy's schemes and before
  authorization handlers run. Authorization and authentication results delegate unchanged.
- `ActorContextMiddleware`: after native authorization, completes establishment for requests
  where no policy invoked the evaluator. Both integration points share successful request
  establishment, so the resolver runs once rather than publishing twice.
- `AddHttpActorContext<TResolver>()`: registers the scoped holder and both aliases through the
  core's `AddActorContext()`, a scoped consumer resolver and a transient wrapper around the
  native `PolicyEvaluator`.
- `UseHttpActorContext()`: adds completion middleware at the consumer-selected pipeline position.

Consumers register native authentication/authorization, then opt into actor establishment:

```csharp
services.AddHttpActorContext<ApplicationActorResolver>();

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseHttpActorContext();
```

Call registration and pipeline setup once: registration throws `InvalidOperationException` when an
`IHttpActorContextResolver` is already registered. The helper registers its own holder, resolver
and `IPolicyEvaluator`; native DI selects the holder and the evaluator for single-service
resolution over earlier registrations. It does not capture an existing evaluator. To wrap a custom
inner evaluator, register the public wrapper after the helper; the last `IPolicyEvaluator`
registration wins:

```csharp
services.AddHttpActorContext<ApplicationActorResolver>();
services.AddTransient<IPolicyEvaluator>(provider => new ActorContextPolicyEvaluator(
    new CustomPolicyEvaluator(provider.GetRequiredService<IAuthorizationService>()),
    provider.GetRequiredService<IHttpActorContextResolver>(),
    provider.GetRequiredService<IActorContextInitializer>()));
```

Do not resolve `IPolicyEvaluator` for the inner evaluator: it would recursively resolve the
wrapper. Consumers can also wire the public holder, wrapper and middleware directly when they
need different service construction. No automatic descriptor decoration, authentication-scheme
registration or new actor policy is introduced. The helpers neither call `AddAuthorization`
nor insert authentication/authorization middleware or choose failure responses.
An evaluator alone misses policy-free requests; middleware alone establishes too late for
authorization handlers. Mapping before policy authentication can capture a different scheme.
Authentication handlers must finish before consuming established actor context.

The private request feature records successful establishment: the published actor and, for
each holder it was published to, the principal that scope presented. Business code reads the
actor only from the scoped accessor. Features are a type-keyed HTTP extension mechanism shared
by servers and middleware, rather than general application storage. The two integration points
use this marker to coordinate one successful resolution per request and one publication per
request scope's holder, without adding HTTP state to the core.
See [native request features](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/request-features?view=aspnetcore-11.0).

## Guarantees and consumer obligations

| Effective request identity | Behavior |
| --- | --- |
| No authenticated identity | Establish explicit anonymity without calling the resolver; native authorization decides access. |
| Authenticated, mapped | Publish the context from one successful resolution into each request scope's holder, preserving explicit actor kind and optional initiator. |
| Authenticated, unmapped or mapped to anonymity | Throw the typed mapping failure; do not invoke downstream authorization/business work. |
| Resolution fault or cancellation | Propagate without retry or partial publication. |
| Principal replaced during resolution | Reject with `InvalidOperationException` without publishing an actor. |
| Principal replaced after establishment in the same request scope | Reject reuse rather than retain a stale actor. |

Native `RequireAuthorization`, `[Authorize]`, named/default/fallback policies and anonymous
metadata keep their native authorization meaning. An authenticated caller on an anonymous
endpoint retains their actor. A named policy deliberately permitting anonymous access sees
the anonymous context. Mapping does not grant permission, change `HttpContext.User`, choose
schemes or turn native challenge/forbid results into library HTTP responses.

The host chooses presentation for `HttpActorResolutionException`; no status/body is built
into the adapter. Consumers validate external identity and decide how to map multiple
authenticated identities, application accounts and attribution.

Use one scoped holder per request scope and establish before parallel business work. A fresh
error scope has its own holder, which receives the first actor. Initialize holders through
this adapter rather than pre-initializing them elsewhere in the same request.
Do not mutate the principal in place, rebind identity, or introduce nested authentication
after publication; error-path re-execution, described below, is the supported exception.
Principal replacement is detected by reference; claim mutation is not inspected.

Re-executing middleware registered before `UseRouting()`, such as `UseExceptionHandler()` or
`UseStatusCodePagesWithReExecute()`, runs establishment again in the same request. When the
first pass established an actor, the adapter keeps it and does not call the resolver again. In
the same scope the principal check is unchanged, so a principal other than the one the first
pass saw is rejected. That includes a policy whose authentication schemes replaced
`HttpContext.User` in the first pass: the re-executed `UseAuthentication()` restores the
default scheme's principal. With `CreateScopeForErrors` or `createScopeForStatusCodePages`, the
fresh scope's holder receives the first actor, and the resolver is not invoked there (the
scope may still construct its own scoped evaluator and resolver). The fresh scope authenticates
the request again, so it may present the first pass's principal object (`UseAuthentication()`
leaves `HttpContext.User` unchanged when the default scheme authenticates nobody), a new object
for the same identity, or a different effective user. For example, when the first pass ran a
policy whose schemes authenticated nobody and the error path authenticates the default scheme,
the error handler sees an authenticated `HttpContext.User` while the actor stays anonymous.
Attribution always stays with the first actor; keeping authentication schemes consistent
between endpoints and their error paths is the consumer's responsibility. The reference check
in a fresh scope therefore starts from the principal present at that scope's first
establishment. A principal replaced in a fresh scope before that point is not detected; the
scope still receives the first actor. Each scope keeps its own check, also when a fresh scope
ends and an outer re-execution runs in the original scope. A request whose first pass
established nothing, because establishment failed or did not run, goes through establishment
again when it is re-executed, and the resolver runs again for an authenticated principal.

## Consumer and evidence

[Wholesale HTTP](../../../samples/Wholesale/Api/README.md) demonstrates native cookie/OIDC
configuration, explicit directory mapping and a consumer-owned mapping-failure response.
[Standalone HTTP tests](../tests/ActorIdentityAspNetCore.Tests/HttpActorTests.cs) use native
protected cookies and a secondary scheme without sample, EF or tenancy dependencies.
The sample's [browser tests](../../../samples/Wholesale/SystemTests/BrowserTests.cs)
exercise live OIDC callbacks with their own topology and trust requirements.

## Not supported

- An OIDC client, user directory or session management. The adapter establishes actor
  attribution through native request authentication and authorization only.
- A default claim name. Claims mapping, provider or email lookup, initiator population and
  propagation of the HTTP actor to workers or messages are excluded by the
  [core limits](../Gloaming.ActorIdentity/README.md#not-supported).
- Proxy deployment and principal-mutation topologies are unproven; consumers prove their own.
