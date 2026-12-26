# Gloaming.Tenancy.AspNetCore

Sets the tenant of each ASP.NET Core request, from the route, the subdomain or a rule of your own, after
authorization and before the endpoint.

## When to use it

- Your ASP.NET Core application reads the tenant through [`Gloaming.Tenancy`](../Gloaming.Tenancy/README.md).
- You want an endpoint without a valid tenant to fail, unless you declare that it may run without one.

Your resolver looks the tenant up and decides whether the caller may work in it. The package takes no tenant
from a request without that decision.

## Install

```bash
dotnet add package Gloaming.Tenancy.AspNetCore
```

It brings `Gloaming.Tenancy`, uses the ASP.NET Core shared framework and references nothing else.

## Example

```csharp
services.AddRouteTenancy<OrganizationTenantResolver>("organization");

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
// With Gloaming.ActorIdentity.AspNetCore, call UseHttpActorContext() here.
app.UseHttpTenantContext();

app.MapGet("/organizations/{organization}/catalog", Catalog);
app.MapGet("/health", Health).AllowAnonymous().AllowTenantless();

internal sealed class OrganizationTenantResolver(OrganizationDirectory organizations)
    : IHttpTenantCandidateResolver
{
    public async ValueTask<TenantContext?> ResolveAsync(
        string? candidate, HttpContext httpContext, CancellationToken cancellationToken)
    {
        if (candidate is null)
            return TenantContext.Tenantless(); // Passes only where AllowTenantless() is declared.

        // Null when the organization is unknown or the user is no member of it.
        string? admitted = await organizations.AdmitAsync(candidate, httpContext.User, cancellationToken);
        return admitted is null ? null : TenantContext.ForTenant(new TenantId(admitted));
    }
}
```

## Guides

- [What your resolver returns](#what-your-resolver-returns) and
  [which endpoints need a tenant](#which-endpoints-need-a-tenant).
- [Registration](#registration), [route values](#route-values) and [subdomains](#subdomains).
- [Pipeline order](#pipeline-order), with endpoints that short-circuit and error pages that run the pipeline
  again.
- [Wholesale Api](../../../samples/Wholesale/Api/README.md): this package together with
  [`Gloaming.ActorIdentity.AspNetCore`](../../Gloaming.ActorIdentity/Gloaming.ActorIdentity.AspNetCore/README.md).

## What your resolver returns

Implement `IHttpTenantCandidateResolver` for a [route value](#route-values) or a [subdomain](#subdomains): it
receives the text from the request as an unverified candidate, or null when the request has none. Implement
`IHttpTenantContextResolver` for a rule of your own, such as the one tenant of a user. Both return:

| Result | What happens |
| --- | --- |
| `TenantContext.ForTenant(tenant)` | The tenant is set, once, and the request goes on |
| `TenantContext.Tenantless()` | The request goes on without a tenant where that is allowed. Elsewhere it fails with `TenantRequiredException` |
| `null` | The request fails with `HttpTenantResolutionException`, also where tenantless work is allowed |

**Return null, not `Tenantless()`, for an unknown, malformed or denied tenant.** The package can't tell the two
apart for you.

- When the request fails, no tenant is set and the endpoint doesn't run. An actor that was set before stays set
  until the request ends.
- An exception from your resolver propagates unchanged, without a retry. You choose the HTTP response for it and
  for the two exceptions above.
- Pass the cancellation token on: it is cancelled when the client aborts the request. A request that is aborted
  before your resolver runs, or by the time it returns, gets no tenant. An abort after that doesn't clear the tenant.
- Don't replace `HttpContext.User`; that fails the request with `InvalidOperationException`. Keep the user, the host
  and the routing as they are for the rest of the operation too: nothing detects a later change.

## Which endpoints need a tenant

Every endpoint needs one unless you say otherwise:

```csharp
app.MapGroup("/tools").AllowTenantless();

services.AddRouteTenancy<OrganizationTenantResolver>("organization", options =>
    options.DefaultRequirement = TenantRequirement.TenantlessAllowed);
app.MapGroup("/organizations/{organization}").RequireTenant();
```

`RequireTenant()` and `AllowTenantless()` add a `[TenantRequirement]` attribute, which you can also put on a
controller or action. The innermost declaration counts, and at one level the last one. An undefined
`DefaultRequirement` fails the start of the host.

- **`AllowTenantless()` still runs the resolver** and sets the tenant that it returns.
- **`AllowAnonymous()` and authorization policies don't change the tenant requirement,** and the requirement doesn't
  change them.
- **Call `RequireTenant()` on the tenant context in your business code too.** It also runs outside HTTP.

## Registration

Call one of these once, and `UseHttpTenantContext()` once:

| Method | Your resolver |
| --- | --- |
| `AddRouteTenancy<TResolver>(routeValueName)` | An `IHttpTenantCandidateResolver`, which gets the route value |
| `AddSubdomainTenancy<TResolver>(baseDomain)` | An `IHttpTenantCandidateResolver`, which gets the subdomain |
| `AddHttpTenantContext<TResolver>()` | An `IHttpTenantContextResolver`, which reads the request itself |
| `AddHttpTenantContext()` | None: register a scoped `IHttpTenantContextResolver` yourself, for example with a factory |

Each registers the holder of the scope's tenant
([`AddTenantContext()`](../Gloaming.Tenancy/README.md#the-holder-of-a-scope)), the options and a check of the
[pipeline order](#pipeline-order), and the first three a scoped resolver. They register nothing for authentication or
authorization. A second resolver through the first three throws `InvalidOperationException`, and so does a later call
that passes an options callback, whatever the callback does; it isn't run. To replace a resolver, register an
`IHttpTenantContextResolver` after the call.

`app.UseMiddleware<TenantContextMiddleware>()` does the same as `UseHttpTenantContext()`. Both fail when the pipeline
is built if none of these methods was called. Constructing the middleware yourself is not supported.

## Pipeline order

Put `UseHttpTenantContext()` after `UseRouting()`, `UseAuthentication()` and `UseAuthorization()`. A
`WebApplication` that never calls `UseRouting()` is in order too, because it adds routing first.

A request that authorization challenges or forbids doesn't reach the resolver, and **authorization handlers can't
read the tenant**, because it isn't set yet. A request that matches no endpoint gets no tenant and runs no resolver.

Two mistakes fail with `InvalidOperationException` while the request is routed, before a resolver or the endpoint
runs:

- **Routing after the middleware.** It throws when it selects an endpoint. This covers `UseRouting()` after
  `UseHttpTenantContext()`, and `UseExceptionHandler()` or `UseStatusCodePagesWithReExecute()` after it, which run the
  pipeline again. Register those before `UseRouting()`.
- **An endpoint that short-circuits and needs a tenant.** `ShortCircuit()` and `MapShortCircuit()` run inside routing,
  before the middleware. Declare `AllowTenantless()` on such an endpoint. It then runs without a resolver, and nothing
  sets a tenant for it. Only as an error page in the same scope can it find the tenant of the
  [first pass](#error-pages-that-run-the-pipeline-again).

**Nothing reports a middleware that you left out,** or a branch of the pipeline without it. An endpoint there that
reads the tenant fails, but one that reads none runs without admission. An endpoint that you select without routing,
by `SetEndpoint()`, skips the two checks above. Selected before the middleware, it is handled there like any other;
selected after it, it runs without admission.

### Error pages that run the pipeline again

`UseExceptionHandler()` and `UseStatusCodePagesWithReExecute()` run the tenant middleware a second time for the same
request:

- **When the first pass set a tenant context, the request keeps it,** and the resolver isn't called again. In a fresh
  scope, with `CreateScopeForErrors` or `createScopeForStatusCodePages`, the scope's holder receives the same
  context.
- **The error endpoint's own requirement applies to that context.** An error endpoint that needs a tenant throws
  `TenantRequiredException` after a tenantless first pass, so declare `AllowTenantless()` on error endpoints.
- **When the first pass set none,** because it matched no endpoint or failed, the second pass resolves the tenant as for
  a new request.

## Route values

`AddRouteTenancy<TResolver>("organization")` passes the route value of that name to your resolver exactly as routed. A
missing value gives a null candidate. A blank one, or one that isn't text, fails the request with
`HttpTenantResolutionException` before the resolver runs. `HttpTenantCandidates.FromRoute(context, name)` does the same
in a resolver of your own.

## Subdomains

`AddSubdomainTenancy<TResolver>("example.com")` passes the one label in front of the base domain, so `alpha` for
`alpha.example.com`. The base domain is an ASCII DNS name; anything else throws `ArgumentException` at registration.
`HttpTenantCandidates.FromSubdomain(context, baseDomain)` does the same in a resolver of your own.

- The label comes in lower case, because host names ignore case and a `TenantId` doesn't. An internationalized
  subdomain comes in its ASCII form (`xn--…`); store that form as the tenant's key.
- The base domain itself gives a null candidate. A port and a dot at the end are ignored.
- Another domain, more than one label, a malformed label and an IP address fail the request with
  `HttpTenantResolutionException`.
- Only the request's `Host` counts, and `X-Forwarded-Host` is never read. Behind a proxy, configure ASP.NET Core's
  forwarded headers for the proxies that you trust.

Host filtering is a call of its own. It must run before the tenant is selected:

```csharp
services.AddHostFiltering(options => options.UseTenantSubdomainHosts(baseDomain));
```

`UseTenantSubdomainHosts` replaces the list of allowed hosts with the base domain and its subdomains, each also with a
dot at the end. The default web host runs host filtering before your pipeline; in another host, call
`UseHostFiltering()`. It admits no tenant, and it lets more than one label through, which the selection above then
refuses.

## Not supported

- A tenant for authorization handlers; see [pipeline order](#pipeline-order).
- Several sources with a fallback between them, and changing the source while the application runs. Write an
  `IHttpTenantContextResolver`.
- Unicode base domains, several base domains, and domains of the tenants' own. Write a resolver for these too.
- What the [core package](../Gloaming.Tenancy/README.md#not-supported) leaves out. A resolved tenant also sets no owner
  on a row; the [save guard](../Gloaming.Tenancy.EntityFrameworkCore/README.md#not-supported) doesn't either.
