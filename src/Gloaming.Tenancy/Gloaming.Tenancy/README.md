# Tenancy

A package-free, independently adoptable library for an operation's explicitly selected
isolation boundary. It has no dependency on actor identity, ASP.NET Core, EF, transports,
Aspire or the sample Access model; its one registration method uses the dependency injection
abstractions in the .NET shared framework. Membership and permissions remain consumer policy.

## Public interface

- `TenantId`: a validated opaque string, preserved and compared exactly.
- `TenantContext.ForTenant(tenant)`: an immutable selected tenant.
- `TenantContext.Tenantless()`: deliberate execution outside a tenant boundary, distinct
  from missing initialization. It grants no unrestricted data access.
- `ITenantContextAccessor.Current`: read-only access to the established context.
- `ITenantContextInitializer.Initialize`: host-facing, single-assignment establishment.
- `TenantContextAccessor`: scope-owned holder implementing both interfaces and `IDisposable`.
- `AddTenantContext()`: registers one scoped holder and resolves both interfaces to it.
- `RequireTenant()`: explicitly checks selection, throwing `TenantRequiredException` for
  deliberate tenantless execution. It does not establish membership or permission.

Consumers choose and resolve a canonical tenant before initialization. The core prescribes
no route, hostname, principal, user-to-tenant relationship or Organization data model.
Organization is the sample's domain/UI term; Tenant is the technical isolation boundary.
A consumer may map an `OrganizationId`, `WorkspaceId` or another domain identifier into
this key without renaming its domain types.

## Consumer setup

```csharp
services.AddTenantContext();

await using var scope = serviceProvider.CreateAsyncScope();
scope.ServiceProvider.GetRequiredService<ITenantContextInitializer>()
    .Initialize(TenantContext.ForTenant(new TenantId(consumerTenantKey)));
```

`AddTenantContext()` resolves the reader and the initializer to the scope's one holder, so the
context a host initializes is the one business code reads. It registers no selection or
admission. A worker, console command or test host calls it; an HTTP host calls
[`AddHttpTenantContext` or one of its presets](../Gloaming.Tenancy.AspNetCore/README.md) instead,
and each includes it.

Calling `AddTenantContext()` again changes nothing a scope resolves. A host whose scopes must start
initialized, such as a worker that begins a row-security transaction before any handler runs,
registers its own scoped `TenantContextAccessor` after this call. A later call replaces that
registration.

Business code injects the read accessor. The host finishes required establishment before
business work and disposes after awaiting all branches. Early reads, repeat initialization
and access after disposal fail. Concurrent reads of the established value are supported;
disposal is idempotent. No ambient state, rebinding, permission check or automatic selection
is introduced. Separate operations use separate scopes.

See [native operation composition](../docs/composition.md), optional
[HTTP admission utilities](../Gloaming.Tenancy.AspNetCore/README.md) and
[ownership validation](../../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore/README.md).

## Not supported

- A stable wire or persistence format for the context, and worker or message propagation. Each
  worker or message operation selects and admits its own tenant in a fresh scope.
- Database isolation. EF ownership filtering and PostgreSQL row security are separate opt-in
  Persistence packages; neither is a dependency of this core.
- Membership, admission and permission checks.
