# Gloaming.ActorIdentity

Who performs an operation, and optionally who caused it: one value for each dependency injection scope,
which the host sets once and business code reads.

An actor here is whoever does the work. It has nothing to do with the actor model of concurrency.

## When to use it

- The same business code runs in HTTP requests, workers and console commands, and needs to know who acts.
- You want a forgotten actor to fail, not to pass for an anonymous one.

It authenticates nobody and grants no permission; your application does both.

## Install

```bash
dotnet add package Gloaming.ActorIdentity
```

It references no other package. In ASP.NET Core, install
[`Gloaming.ActorIdentity.AspNetCore`](../Gloaming.ActorIdentity.AspNetCore/README.md), which brings this
one and sets the actor of each request.

## Example

```csharp
services.AddActorContext();

await using var scope = serviceProvider.CreateAsyncScope();
scope.ServiceProvider.GetRequiredService<IActorContextInitializer>()
    .Initialize(new ActorContext(
        Actor.System(new ActorId("sample.maintenance")),
        initiator: knownInitiator));

// Business code injects the reader.
public sealed class CloseMonth(IActorContextAccessor actors)
{
    public void Run()
    {
        IdentifiedActor actor = actors.Current.RequireIdentifiedActor();
        // actor.Kind is Human or System, and actor.Id is never null.
    }
}
```

## Guides

- [Actor and tenant in one operation](../../Gloaming.Tenancy/README.md#actor-and-tenant-in-one-operation):
  this package together with `Gloaming.Tenancy`.
- [The sample's actor resolver](../../../samples/Wholesale/Api/HttpIntegration/ApplicationActorResolver.cs):
  the issuer and subject of an OIDC login mapped to a user of the application.

## Values

- **`ActorId`** is your key for one actor: any string that is not blank, kept as given and compared
  ordinally. Choose keys that stay the same and mean one actor.
- **`Actor`** is `Actor.Human(id)`, `Actor.System(id)` or `Actor.Anonymous`. A human and a system actor
  with the same key are different actors. `ActorKind` starts at 1, so 0 is no kind.
- **`ActorContext`** holds the actor and, if you know it, the initiator: the identity that caused the
  work. An initiator grants no authority, and nothing fills it in for you.

`RequireIdentifiedActor()` returns the executing actor and throws `IdentifiedActorRequiredException` when
it is anonymous. It looks neither at the initiator nor at trust or permission.

## The holder of a scope

`AddActorContext()` registers one `ActorContextAccessor` for each scope and resolves both the reader,
`IActorContextAccessor`, and the initializer, `IActorContextInitializer`, to it. It registers nothing that
finds the actor: a worker, a console command or a test host initializes each scope itself.

- **Initialize once,** before business work starts. A second call throws `InvalidOperationException` and
  keeps the first value.
- **Reading too early fails.** `Current` throws `InvalidOperationException` until the scope is initialized.
  Anonymous work needs an explicit `new ActorContext(Actor.Anonymous)`.
- **Reading is safe from parallel branches.** The host disposes the scope after all of them finished;
  `Current` and `Initialize` then throw `ObjectDisposedException`. A value that code read before stays
  usable, and disposal cancels, saves and commits nothing.
- **A new scope starts empty,** also a child scope.

Calling `AddActorContext()` again changes nothing that a scope resolves. A host whose scopes must start
initialized, such as a worker that runs every operation as one system actor, registers its own scoped
`ActorContextAccessor` after this call. A later `AddActorContext()` replaces that registration.

## Not supported

- A stored or wire format for the context, and passing it to another process or message. A worker or
  message handler initializes its own scope.
- Finding the actor: authentication, claims mapping, and a lookup by email or at an identity provider.
- Authorization.
