# 0002: Establish HTTP actors after the endpoint's authentication

Date: 2026-10-05. Status: Implemented.

## Context

The immutable actor core is independent of ASP.NET Core, tenant selection and the consumer's access rules.
HTTP consumers need the actor before business work and before any authorization handler that reads it. An
endpoint's policy can authenticate other schemes than the default one, while a request without a policy may
never invoke a policy evaluator. Authorization and challenges must stay under the consumer's control.

## Decision

An optional ASP.NET Core adapter maps the effective user to an actor through a resolver that the consumer
writes. The actor is set in two places, because neither reaches every request in time: a wrapper around the
`IPolicyEvaluator`, after the policy's schemes have authenticated and before authorization, and a middleware
for requests without a policy. Whichever comes first resolves the actor, and the other reuses it.

- **ASP.NET Core stays visible and unchanged.** The adapter selects no scheme, adds no policy, maps no claim
  by convention and chooses no response for a failure. A consumer with its own evaluator registers the
  wrapper itself; no existing registration is discovered.
- **An authenticated user never silently becomes anonymous.** Only an unauthenticated request gets the
  anonymous actor, and a failed mapping throws.
- **The adapter depends only on `Gloaming.ActorIdentity` and ASP.NET Core.** Cookies, OIDC and account rules
  stay with the consumer.

## Consequences and limits

Authorization handlers can read the actor without a replacement of ASP.NET Core's own enforcement. A correct
setup needs both the wrapper and the middleware.

One request has one immutable actor from at most one successful resolution. When error handling runs the
pipeline again in a fresh scope, that scope gets the first actor, whoever the user is there, so keeping the
schemes consistent across error pages is the consumer's responsibility. A principal that is replaced after
the actor was set is refused within a scope; one that is changed in place isn't noticed.

The [package README](../../src/Gloaming.ActorIdentity/Gloaming.ActorIdentity.AspNetCore/README.md) has the
setup and the cases.
