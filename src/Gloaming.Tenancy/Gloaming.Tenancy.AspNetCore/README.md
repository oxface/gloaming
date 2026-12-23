# HTTP tenant establishment

An optional adapter for [Tenancy](../Gloaming.Tenancy/README.md), referencing only that
core and the native ASP.NET Core framework. It works without ActorIdentity, EF, an identity
provider or the sample Access model. The consumer supplies resolution and admission.

## Explicit composition

```csharp
services.AddRouteTenancy<OrganizationTenantResolver>("organization");

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
// If adopted, complete actor establishment here with UseHttpActorContext().
app.UseHttpTenantContext();

app.MapGet("/health", Health).AllowAnonymous().AllowTenantless();
app.MapGet("/organizations/{organization}/catalog", Catalog).AllowAnonymous();
app.MapGroup("/tenantless-tools").AllowTenantless();
```

Choose one registration path and add the middleware once. The presets register a scoped tenant
holder and its read/initialization aliases (the core's `AddTenantContext()`), validated options,
the routing guard and a scoped consumer resolver. They register no authentication,
authorization policy or evaluator. A preset throws `InvalidOperationException` when a resolver is
already registered; to replace its resolver, register an `IHttpTenantContextResolver` after it.

To register the resolver yourself (for example, with a scoped factory), use the non-generic
`AddHttpTenantContext()` instead of a preset. It registers the same holder, options and guard.

```csharp
services.AddHttpTenantContext();
services.AddScoped<IHttpTenantContextResolver>(provider =>
    new OrganizationTenantResolver(provider.GetRequiredService<OrganizationDirectory>()));

// In the same pipeline position shown above, use the extension or the native equivalent:
app.UseMiddleware<TenantContextMiddleware>();
```

Both middleware entry points require the guard from the application's services; a host that
only hand-wires the resolver, holder and options fails during pipeline construction. Replace
those common registrations with `AddHttpTenantContext()`. Let ASP.NET Core activate the
middleware without explicit constructor arguments; constructing it yourself is not supported.

`TenantContextMiddleware` runs after native authorization and any adopted actor completion.
Native challenges/forbids happen first and do not resolve a tenant. Establishment includes
the consumer resolver's explicit admission checks before downstream work. The tenant is
**not available inside native authorization handlers** in this composition.

## Pipeline order

Put the tenant middleware after `UseRouting()`. A `WebApplication` that never calls
`UseRouting()` is also ordered correctly, because the host adds routing first. Every supported
registration path adds the same routing matcher policy, which covers every endpoint. Like
native authorization with a missing `UseAuthorization()`, a misconfigured pipeline fails
with `InvalidOperationException` before resolution or endpoint work:

- **Routing after establishment.** If routing selects an endpoint downstream of the middleware,
  routing throws. That covers `UseRouting()` called after `UseHttpTenantContext()` and
  re-executing middleware, such as `UseExceptionHandler()` or
  `UseStatusCodePagesWithReExecute()`, registered after it; register those before
  `UseRouting()`. Requests for which routing selects no endpoint are unaffected in either
  order.
- **Short-circuit endpoints.** Native `ShortCircuit()` endpoints execute inside routing, before
  this middleware. Selecting one whose effective requirement is `Required`, whether declared
  or the default, throws. Declare `AllowTenantless()` to short-circuit an endpoint, including
  `MapShortCircuit()` prefixes under a required default. It then runs without resolving or
  publishing a tenant.

Re-executing middleware registered before `UseRouting()` runs the tenant middleware again in
the same request. When the first pass established a context, the middleware keeps it: it does
not call the resolver again, and the re-executed endpoint's requirement applies to that first
context, so a `Required` error endpoint after a tenantless first pass throws
`TenantRequiredException`. With `CreateScopeForErrors` or `createScopeForStatusCodePages`, the
fresh scope's holder receives the same context. A request whose first pass established nothing,
because routing selected no endpoint or establishment failed, is resolved normally when it is
re-executed. The core's single-assignment rule is unchanged: code that initializes another
context in the same scope still fails.

The policy runs during native route matching, including in branches that do not use the
middleware. It does not detect complete middleware omission for ordinary endpoints. In that
case tenant reads still fail because no tenant is published, but endpoint code that reads no
tenant runs without admission. Endpoint selection that bypasses routing, such as a direct
`SetEndpoint()` call, is likewise outside the policy.

The routing guard recognizes a short-circuit endpoint as routing does, by its
`IShortCircuitMetadata`, whichever type implements that interface. The
[pipeline tests](../tests/TenancyAspNetCore.Tests/PipelineOrderTests.cs) check the behavior of both
native short-circuit APIs; rerun them when upgrading ASP.NET Core.

## Resolver contract

For route/subdomain presets, implement
`IHttpTenantCandidateResolver.ResolveAsync(string? candidate, HttpContext, CancellationToken)`
to map the supplied untrusted candidate and complete admission. Null candidate means absence;
the consumer deliberately chooses whether that produces tenantless execution. Malformed
candidate extraction fails before the consumer resolver is called.

For a custom strategy, use `AddHttpTenantContext<MyResolver>()` and implement
`IHttpTenantContextResolver.ResolveAsync(HttpContext, CancellationToken)` to own selection
as well. This remains the escape hatch for user-to-tenant lookup and other strategies.
Both interfaces share the result contract:

| Result                            | Meaning                                                                                                      |
| --------------------------------- | ------------------------------------------------------------------------------------------------------------ |
| `TenantContext.ForTenant(tenant)` | Canonical admitted tenant; publish once and continue.                                                        |
| `TenantContext.Tenantless()`      | Deliberate absence; publish only when tenantless work is permitted.                                          |
| `null`                            | Resolution/admission failed; throw `HttpTenantResolutionException`, even where tenantless work is permitted. |

Unknown, malformed and denied selections must not become tenantless. The library cannot
infer arbitrary resolver input; the consumer must preserve that distinction. Lookup,
membership, permissions, canonicalization and HTTP failure responses remain consumer-owned.
Consumer exceptions propagate unchanged, without retries or response normalization.

The middleware checks `RequestAborted` at entry and after awaiting resolution, before
publication. It rejects principal replacement during resolution with `InvalidOperationException`:
that is a host programming error, not a resolution failure. Keep the principal and
routing/host information stable throughout the operation. Failed resolution publishes no
tenant and invokes no endpoint work; an actor already established by another adapter remains
published until the host aborts/disposes that request scope. Publication is not atomic across
segments. Unmatched requests skip tenant establishment. Re-execution and permitted native
short circuits follow the rules under [Pipeline order](#pipeline-order).

## Requirements and overrides

`HttpTenantContextOptions.DefaultRequirement` defaults to `TenantRequirement.Required` (1).
Use `TenantlessAllowed` (2) for a different global policy:

```csharp
services.AddRouteTenancy<MyResolver>("organization", options =>
    options.DefaultRequirement = TenantRequirement.TenantlessAllowed);
app.MapGroup("/organizations/{organization}").RequireTenant();
```

Undefined values, including 0, fail configuration. `.RequireTenant()` and `.AllowTenantless()`
attach `TenantRequirementAttribute`, also usable on controllers/actions. Native ordered
endpoint metadata selects the most significant declaration: inner groups/actions/endpoints
override outer declarations, and later metadata at the same level wins. There is no separate
precedence engine.

On ordinary endpoints, `AllowTenantless()` still resolves and retains a valid supplied tenant.
Permitted native short circuits do not run tenant resolution or publish a tenant.

`AllowAnonymous()` does not relax tenancy; named/default/fallback authorization policies
cannot remove the independent requirement. Explicit tenantless results on required endpoints
propagate the core `TenantRequiredException` before publication. Keep tenant guards at
capability entry points for calls that bypass HTTP.

## Optional selection utilities

Use `AddSubdomainTenancy<OrganizationTenantResolver>(baseDomain)` instead of route registration
to choose one-label subdomain selection at startup. Invalid base-domain configuration fails
registration. Both presets use the same middleware and
consumer resolver; choose exactly one registration path.

Host filtering is a separate, explicit native call:

```csharp
services.AddSubdomainTenancy<OrganizationTenantResolver>(baseDomain);
services.AddHostFiltering(options => options.UseTenantSubdomainHosts(baseDomain));
```

`UseTenantSubdomainHosts` replaces the native allowed-host list with the validated apex and
subdomain patterns, including terminal-dot forms. Consumers can edit/add native host patterns
and retain control of other filtering options and proxy trust. The utility neither performs
tenant admission nor constrains wildcard matching to one label; tenant candidate extraction
enforces that stricter boundary. Ensure native host filtering runs before selection (the
default native web host supplies it; alternate hosts can explicitly use `UseHostFiltering`).
[Host-selection tests](../tests/TenancyAspNetCore.Tests/HostSelectionTests.cs) run the replaced
list through native host filtering in a test web host.

`HttpTenantCandidates.FromRoute(context, routeValueName)` reads one named route value.
Missing/null means no candidate; present values must be nonblank strings. Accepted text is
preserved exactly, without trimming, case conversion or slug/GUID rules.

`FromSubdomain(context, baseDomain)` reads only the request's `Host`, omitting the port. It
accepts one ASCII DNS label beneath an explicitly configured ASCII DNS base domain,
comparing DNS case insensitively and allowing a terminal dot. It returns the label in lower
case, because host names are case-insensitive and `TenantId` is not. The candidate for an
internationalized subdomain is its ASCII (`xn--`) form in lower case; store that form as the
tenant key. For a host sent in ASCII, the candidate is exactly the label that was sent, in
lower case, so it does not depend on the platform's IDNA tables. The apex means absence;
wrong suffixes, nested prefixes, malformed labels and IP hosts throw the typed resolution
failure. Invalid base-domain configuration throws an argument error.

Neither candidate utility performs admission or chooses a strategy. Native host filtering and trusted
forwarded-header configuration belong to the consumer before selection. Raw `X-Forwarded-Host`
is never read. Native filtering may reject a host before candidate extraction; the opt-in
host-options utility supplies both terminal-dot variants. A user-to-tenant resolver can use
neither helper.

[Standalone HTTP tests](../tests/TenancyAspNetCore.Tests/HttpTenantTests.cs) exercise the
adapter without an actor dependency. [Wholesale HTTP](../../../samples/Wholesale/Api/README.md)
composes both adapters with Organization admission and guarded Inventory reads.

## Not supported

- Establishing the tenant before native authorization; see
  [explicit composition](#explicit-composition).
- A route/host/claim fallback chain or a live strategy switch.
- Unicode/IDN host conversion, custom domains and multiple base domains; supply a custom resolver.
- Tenant-value stamping, which
  [ownership validation](../../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore/README.md#not-supported)
  never does either, and anything the [core limits](../Gloaming.Tenancy/README.md#not-supported)
  exclude: successful HTTP admission adds none of it.
