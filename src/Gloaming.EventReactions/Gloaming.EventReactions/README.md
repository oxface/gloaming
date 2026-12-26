# Gloaming.EventReactions

Collects the events that your objects raise and passes each one to its reactions, in order, before you save and
commit.

## When to use it

One change must cause another in the same transaction, and the object that makes the first shouldn't know the second.
Call a method instead when the order of the steps, a branch or a result matters to the reader: subscriptions hide
those.

With EF Core, use
[Gloaming.EventReactions.EntityFrameworkCore](../Gloaming.EventReactions.EntityFrameworkCore/README.md), which runs
this as part of a save. For work after the commit, in another module or outside the database, use
[Gloaming.Messaging](../../Gloaming.Messaging/README.md): nothing here is stored.

## Install

```bash
dotnet add package Gloaming.EventReactions
```

It brings no other package.

## Example

```csharp
public sealed record ItemAccepted(Guid Id);

var pending = new PendingEvents();
var registry = new EventReactionRegistry<ImportScope>();
registry.Add<ItemAccepted>(new RecordAcceptedItem()); // an IEventReaction<ItemAccepted>
var dispatcher = new EventReactionDispatcher<ImportScope>(registry, pending);

pending.Raise(new ItemAccepted(id));
await dispatcher.DispatchAsync(new ImportBuffers(import), cancellationToken);
// Then you save and commit.

// The buffers of other objects, asked for again on every wave.
sealed class ImportBuffers(ImportRun import) : IPendingEventSource
{
    public IEnumerable<PendingEvents> Collect() => [import.Events];
}
```

## Guides

- [Raise events](#raise-events), [how a dispatch runs](#how-a-dispatch-runs) and [after a failure](#after-a-failure).
- [Reactions while EF Core saves](../Gloaming.EventReactions.EntityFrameworkCore/README.md).
- [ADR 0016](../../../docs/adr/0016-local-domain-event-dispatch.md): the reasons for the design.

## Raise events

An event is any record or class of yours. Any object can own a `PendingEvents` and call `Raise` on it; neither needs a
base type or an interface of this package. The buffer that you give the dispatcher is always collected, and `Sink` and
`PendingCount` show that one only. Every other buffer comes from the `IPendingEventSource` that you pass to the
dispatch. **An event in a buffer that no source returns is not handled, and nothing reports it.**

The type argument, `ImportScope` in the example, only keeps the reactions of one registry apart from those of another.
It can be any type.

## How a dispatch runs

1. It collects the buffers and empties them. All their events are one wave, in the order in which they were raised,
   across all buffers.
2. For each event it calls the reactions to **exactly its type**, one after another in the order of registration. An
   event without a reaction fails the dispatch with `InvalidOperationException`; a reaction to a base type or
   interface doesn't count.
3. It collects again: events that the reactions raised, and buffers that the source returns now, are the next wave. It
   ends with a wave without events.

- **Return every buffer from the start.** An event in a buffer that appears later is handled in a later wave, although
  it was raised before work that is already done.
- **Two equal events are two events,** also when it is the same object raised twice. A buffer that is returned twice
  is collected once.
- **The order is that of `Raise` in this process.** It isn't stored and says nothing about time or other processes.
- **At most 128 reaction calls** in one dispatch, unless you give the constructor another positive number. One more
  fails with `InvalidOperationException`. This stops a loop, not a reaction that hangs.
- **`Dispatch` is for synchronous code.** It calls reactions that also implement `ISynchronousEventReaction<TEvent>`,
  and fails with `InvalidOperationException` when it reaches one that doesn't. Reactions before that one have already
  run.

Register every reaction before you construct a dispatcher: after that, `Add` throws `InvalidOperationException`, as it
does for the same instance twice for one event.

## After a failure

When a reaction or a source throws, the limit is reached, a reaction dispatches again or you cancel, the dispatcher
refuses every later call. The events were removed before they were handled, and no rollback puts them back or undoes a
change to your objects. Roll back, discard the dispatcher, the buffers and the objects, load again and decide again.
That also holds when the dispatch succeeds and your save or commit fails afterwards.

One operation uses a dispatcher, its buffers and its reactions, and doesn't use them concurrently. You can dispatch
again after a success; only new events are handled.

## Not supported

- Saving, validating and transactions: those are yours.
- Storing events, sending them later or to another module, and a record of what was handled.
- Finding reactions or buffers by scanning.
