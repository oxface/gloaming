# Actor identity

A package-free, independently adoptable library for the identity performing an operation
and optional initiator attribution. It has no dependency on tenancy, ASP.NET Core, EF,
transports, Aspire or sample Access types; its one registration method uses the dependency
injection abstractions in the .NET shared framework. Actor denotes attribution, not the actor
concurrency model. Consumers authenticate identities and authorize work.

## Public interface

- `ActorId`: a validated opaque string, preserved and compared exactly.
- `Actor`: explicitly anonymous, human or system. Human/system kind distinguishes identical
  key text. `ActorKind` has explicit values Anonymous=1, Human=2, System=3; 0 is invalid.
- `ActorContext`: immutable actor and optional initiator. Construct with
  `new ActorContext(actor, initiator)`; `new ActorContext(Actor.Anonymous)` deliberately
  establishes anonymity. No tenant choice is required.
- `IActorContextAccessor.Current`: read-only access to the established context.
- `IActorContextInitializer.Initialize`: host-facing, single-assignment establishment.
- `ActorContextAccessor`: scope-owned holder implementing both interfaces and `IDisposable`.
- `AddActorContext()`: registers one scoped holder and resolves both interfaces to it.
- `RequireIdentifiedActor()`: returns the executing actor as an `IdentifiedActor`, whose `Kind`
  is human or system and whose `Id` is never null, and throws `IdentifiedActorRequiredException`
  for anonymity. It does not check trust or permission.

The host owns the scope and finishes establishment before business work begins. Early reads,
repeat initialization and access after disposal fail. Concurrent reads after initialization
are supported; disposal is idempotent. Scope disposal does not revoke captured values,
cancel work, save or commit. Different operations establish different scopes.

## Consumer setup

Register the holder and initialize each operation scope:

```csharp
services.AddActorContext();

await using var scope = serviceProvider.CreateAsyncScope();
scope.ServiceProvider.GetRequiredService<IActorContextInitializer>()
    .Initialize(new ActorContext(
        Actor.System(new ActorId("sample.maintenance")),
        initiator: knownInitiator));
```

`AddActorContext()` resolves the reader and the initializer to the scope's one holder, so the
context a host initializes is the one business code reads. It registers no actor resolution. A
worker, console command or test host calls it; an HTTP host calls
[`AddHttpActorContext`](../Gloaming.ActorIdentity.AspNetCore/README.md) instead, which includes
it.

Calling `AddActorContext()` again changes nothing a scope resolves. A host whose scopes must start
initialized, such as a worker that runs every operation as one system actor, registers its own
scoped `ActorContextAccessor` after this call. A later call replaces that registration.

Business code injects the read accessor. The consumer supplies trusted canonical keys,
optional attribution and authorization. For OIDC, the sample's
[actor resolver](../../../samples/Wholesale/Api/HttpIntegration/ApplicationActorResolver.cs)
maps validated issuer/subject to a globally unique application user in consumer-owned Access
code.

See [native operation composition](../../Gloaming.Tenancy/docs/composition.md) and optional
[ASP.NET Core integration](../Gloaming.ActorIdentity.AspNetCore/README.md).

## Not supported

- A stable wire or persistence format for the context, and cross-process or automatic message
  propagation. A worker or message handler initializes its own scope; a captured operation
  scope is never transferred.
- Identity-provider or email lookup, claims mapping, authentication-scheme registration and
  authorization. These are consumer policy.
- Implicit initiator population or propagation.
