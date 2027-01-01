# Gloaming.Tenancy

The tenant that an operation works in: one value for each dependency injection scope, which the host sets
once and business code reads.

## When to use it

- The same business code runs in HTTP requests, workers and console commands, and needs to know the tenant.
- You want a forgotten tenant to fail, not to pass for work outside every tenant.

It decides nothing: your application finds the tenant and checks that the caller may work in it. It also
**isolates no data**. For that, add the
[ownership filter and save guard](../Gloaming.Tenancy.EntityFrameworkCore/README.md) for EF Core, and
[row security](../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md) on PostgreSQL.

## Install

```bash
dotnet add package Gloaming.Tenancy
```

It references no other package. In ASP.NET Core, install
[`Gloaming.Tenancy.AspNetCore`](../Gloaming.Tenancy.AspNetCore/README.md), which brings this one and sets
the tenant of each request.

## Example

```csharp
services.AddTenantContext();

await using var scope = serviceProvider.CreateAsyncScope();
scope.ServiceProvider.GetRequiredService<ITenantContextInitializer>()
    .Initialize(TenantContext.ForTenant(new TenantId(admittedTenantKey)));

// Business code injects the reader.
public sealed class CloseMonth(ITenantContextAccessor tenants)
{
    public void Run()
    {
        TenantId tenant = tenants.Current.RequireTenant();
    }
}
```

An operation that creates its own scopes takes a [scope factory for one tenant](#scopes-that-another-operation-creates).

## Guides

- [Actor and tenant in one operation](../README.md#actor-and-tenant-in-one-operation): this package
  together with `Gloaming.ActorIdentity`.
- [PersistenceDemo](../samples/PersistenceDemo/README.md): a console program with two tenants and EF Core on
  PostgreSQL.

## Values

- **`TenantId`** is your key for one tenant: any string that is not blank, kept as given and compared
  ordinally. Choose one spelling for each tenant. Your domain can call it an organization or a workspace,
  with an ID type of its own that you map to this key.
- **`TenantContext`** is `TenantContext.ForTenant(tenant)`, or `TenantContext.Tenantless()` for work that is
  deliberately outside every tenant. Tenantless work gets no access to the data of all tenants by that.

`RequireTenant()` returns the tenant and throws `TenantRequiredException` when the context is tenantless. It
checks no membership and no permission.

## The holder of a scope

`AddTenantContext()` registers one `TenantContextAccessor` for each scope and resolves both the reader,
`ITenantContextAccessor`, and the initializer, `ITenantContextInitializer`, to it. It registers nothing that
finds or checks the tenant: a worker, a console command or a test host initializes each scope itself.

- **Initialize once,** before business work starts. A second call throws `InvalidOperationException` and
  keeps the first value.
- **Reading too early fails.** `Current` throws `InvalidOperationException` until the scope is initialized.
- **Reading is safe from parallel branches.** The host disposes the scope after all of them finished;
  `Current` and `Initialize` then throw `ObjectDisposedException`.
- **A new scope starts empty,** also a child scope.

Calling `AddTenantContext()` again changes nothing that a scope resolves. A host whose scopes must start
initialized, such as a worker that begins a row security transaction before any handler runs, registers its
own scoped `TenantContextAccessor` after this call. A later `AddTenantContext()` replaces that registration.

## Scopes that another operation creates

Some operations take an `IServiceScopeFactory` and create their scopes themselves, such as a
[regeneration](../../Gloaming.EventSourcing/docs/maintenance.md#regenerate-one-stream) with one scope for each attempt.
`ForTenantContext` wraps the factory, so that every scope starts with the tenant that you admitted:

```csharp
var tenant = TenantContext.ForTenant(new TenantId(admittedTenantKey));
var regenerator = new AggregateRegenerator<Ledger, LedgerDatabase>(scopes.ForTenantContext(tenant));
```

- **It initializes the scope's `ITenantContextInitializer`** before it returns the scope, so `AddTenantContext()` or a
  registration of your own has to be there. In a scope that already starts initialized, that fails.
- **When that fails, the scope is disposed** and the exception reaches the caller. If disposing fails too, an
  `AggregateException` has both.
- **Only the scopes of this factory** get the tenant. An `IServiceScopeFactory` that is injected inside one of them
  creates empty scopes.

It sets nothing else. For a scope that needs more, such as an actor, write an `IServiceScopeFactory` of your own that
creates the scope, initializes both and disposes the scope when that fails. In a scope that you create yourself,
initialize the holder as in the [example](#example).

## Not supported

- A stored or wire format for the context, and passing it to another process or message. A worker or
  message handler finds and admits its own tenant in a fresh scope.
- Finding the tenant, membership and permission checks.
