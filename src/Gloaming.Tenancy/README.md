# Tenancy family

The tenant that an operation works in, and what keeps the data of tenants apart: an HTTP middleware, an EF
Core filter with a save guard, and PostgreSQL row security.

| Package | Use it for |
| --- | --- |
| [Gloaming.Tenancy](Gloaming.Tenancy/README.md) | The tenant values, the holder of an operation's tenant with its registration, and the check that there is one. It references no other package and isolates no data. |
| [Gloaming.Tenancy.AspNetCore](Gloaming.Tenancy.AspNetCore/README.md) | ASP.NET Core: sets the tenant of a request after authorization, from the route, the subdomain or a rule of your own. |
| [Gloaming.Tenancy.EntityFrameworkCore](Gloaming.Tenancy.EntityFrameworkCore/README.md) | EF Core on any of the supported databases: queries return only the tenant's rows, and a save refuses rows of another tenant. It doesn't reference `Gloaming.Tenancy`. |
| [Gloaming.Tenancy.EntityFrameworkCore.Postgres](Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md) | PostgreSQL row security under it: the database applies the tenant's policy to all SQL of the application's login. |

The [Wholesale Api](../../samples/Wholesale/Api/README.md) uses all four packages, and
[PersistenceDemo](samples/PersistenceDemo/README.md) the first and the third. The
[test guide](../../tests/README.md#maintained-suites) lists the suites.

## Actor and tenant in one operation

`Gloaming.ActorIdentity` and `Gloaming.Tenancy` don't know each other. Use one, or both as here, without
EF Core, HTTP or a host:

```csharp
var services = new ServiceCollection();
services.AddActorContext();
services.AddTenantContext();

using var provider = services.BuildServiceProvider(
    new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
await using var operation = provider.CreateAsyncScope();
var scope = operation.ServiceProvider;
scope.GetRequiredService<IActorContextInitializer>().Initialize(
    new ActorContext(Actor.System(new ActorId("invoice-worker")),
        Actor.Human(new ActorId("user-7"))));
scope.GetRequiredService<ITenantContextInitializer>().Initialize(
    TenantContext.ForTenant(new TenantId("tenant-a")));

// Resolve and call business code only now.
var actor = scope.GetRequiredService<IActorContextAccessor>().Current.RequireIdentifiedActor();
var tenant = scope.GetRequiredService<ITenantContextAccessor>().Current.RequireTenant();
```

The literal keys stand for values that your host has authenticated and admitted; setting them proves
neither.

- **One scope for one operation.** Each iteration of a worker gets its own scope. A child scope starts empty
  and doesn't inherit the values. Dispose the scope when all of the operation's work has finished.
- **Two values, set one after the other.** If setting the second fails, dispose the scope and run no
  business work. The first value can't be reset.
- **Set both before parallel work starts.** Reading them in parallel is safe. That makes no other scoped
  service safe for parallel use, such as a `DbContext`.
- **Business code checks what it needs.** `RequireIdentifiedActor()` is not satisfied by an initiator, nor
  `RequireTenant()` by an identified actor. Anonymous and tenantless are values that you set on purpose.
  They are no default for a missing one and give no access to another tenant.

In ASP.NET Core, [the actor middleware](../Gloaming.ActorIdentity/Gloaming.ActorIdentity.AspNetCore/README.md)
and then [the tenant middleware](Gloaming.Tenancy.AspNetCore/README.md) set the two values. The
[application patterns](../../modular-monolith-patterns/README.md) cover module boundaries and persistence.
