# 0002: Establish HTTP actors after effective native authentication

Date: 2026-10-05. Status: Implemented.

## Context

The immutable actor core is independent of ASP.NET Core, tenant selection and consumer
Access. HTTP consumers need its context before business work and any authorization handler
that reads the application actor. Endpoint policies can authenticate different schemes from
the default scheme, while a request without a policy may never invoke a policy evaluator.
Native authorization and challenge behavior must remain consumer-controlled.

## Decision

Provide an optional ActorIdentity ASP.NET Core adapter with an explicit consumer resolver.
Consumers wrap a selected native `IPolicyEvaluator` to establish actor context after its
policy authentication and before authorization. Separate downstream middleware completes
establishment for policy-free requests. A request feature coordinates successful publication
between those paths without rebinding the core or introducing ambient context.

Keep registration, native authentication/authorization and both integration points visible
in consumer code. The adapter does not select schemes, add actor authorization policies,
discover identities, map claims by convention or choose HTTP failure responses. The resolver
maps the effective authenticated principal; unauthenticated execution establishes explicit
anonymity. An authenticated principal cannot silently become anonymous after failed mapping.

Explicit registration/pipeline helpers may group the holder aliases, resolver and evaluator
wrapper. Their effects remain documented; a consumer with a custom inner evaluator registers the
wrapper itself, and no existing service descriptor is discovered. Consumers retain native
authentication/authorization setup, middleware order and direct composition when needed.

The adapter depends only on ActorIdentity and the native ASP.NET Core framework. Both
ActorIdentity and Tenancy remain independently adoptable package-free cores. Provider-specific
cookie/OIDC setup and external-identity/account policy stay in the consumer.

## Consequences and limits

Consumer authorization handlers can read established attribution without replacing native
policy enforcement. Correct composition requires the wrapper and completion middleware;
there is no automatic registration or hidden policy evaluation pass. Consumer-selected inner
evaluators remain explicit, and the host chooses mapping-failure presentation.

One request has one immutable actor context from at most one successful resolution. When error
handling re-executes the pipeline in a fresh request scope (`CreateScopeForErrors`,
`createScopeForStatusCodePages`), that scope's holder receives the first actor without a second
resolution. Principal replacement after publication is rejected within each request scope. A
fresh scope's check starts from the principal its own authentication presents, which can be a
different effective user when it runs other schemes; attribution still stays with the first
actor, and keeping schemes consistent across error paths is the consumer's responsibility.
Mutation in place and identity rebinding are outside this composition.
Full remote OIDC/session topology and tenant admission need separate evidence.

See [the adapter recipe](../../src/Gloaming.ActorIdentity/Gloaming.ActorIdentity.AspNetCore/README.md) for setup and executable request proofs.
