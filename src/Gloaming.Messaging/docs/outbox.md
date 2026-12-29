# Outbox

This guide is for a module that sends messages. The outbox stores a message in the transaction of the
business change and publishes it later, outside that transaction. It covers enqueue, dispatch and what your
publisher must do; [outbox recovery](outbox-recovery.md) covers failed publications.

The [PostgreSQL](../Gloaming.Messaging.Postgres/README.md), [SQL
Server](../Gloaming.Messaging.SqlServer/README.md) and [SQLite](../Gloaming.Messaging.Sqlite/README.md)
packages implement `IOutbox<TStore>` and `IOutboxDispatcher<TStore>`. Each README has the table, the
registration and what differs on its database. The [first outbox](../samples/FirstOutbox/README.md) is a
complete program, with the packages to install.

## Enqueue

Create the outbox table in the module's own migrations, from the storage package's DDL or its EF mapping.
`EnqueueAsync` then inserts the row at once, with SQL on the transaction you pass, and never commits. An EF
caller begins the transaction through its context and passes `GetDbTransaction()`:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
// Decide, and change the tracked business state.
await outbox.EnqueueAsync(transaction.GetDbTransaction(), message, cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

- **Commit only when every write succeeded.** The message is written before the context saves. A caller that
  catches a failed save and commits anyway commits the message without the business change.
- **The message doesn't protect the decision.** Keep the concurrency check that your business change needs.
  Enqueue accepts every isolation level. When your database refuses the transaction, for example with a
  serialization failure, run the whole decision again in a new one.
- **One transaction.** Several contexts can take part only when they share one connection and transaction.
- **An event-sourced module enqueues explicitly**, beside the events it appends. Rebuilding or replaying a
  projection sends nothing.
- A message ID that is already in the table fails with the driver's unique violation, and a payload over the
  [budget](../Gloaming.Messaging/README.md#payload-admission) with `JsonException`.

## Dispatch

`DispatchNextAsync(connection, ct)` takes an open connection without a transaction and begins its own short
transactions on it. It never opens or closes the connection. Each call handles at most one message:

1. It claims an eligible message and commits the claim: a new lease token, a lease that expires by the
   database's clock, and one more attempt. Competing dispatchers don't get a message whose lease is live.
   The message that has been available longest comes first, then the one queued first. This is a preference,
   not an order you can rely on.
2. It calls your publisher, outside any transaction, so it holds no lock during network work.
3. It records completion, or a failure, in another short transaction, if the row still carries its lease
   token. Every claim writes a new token, so a slow publisher can't change what a later claim did. A lease
   that has expired still records the outcome when nobody has claimed the message again.

| Result | Meaning |
| --- | --- |
| `NoWork` | Nothing could be claimed at that moment. Messages can still wait for a later time, or be leased. |
| `Published` | The publisher returned, and the completion is committed. |
| `FailureRecorded` | The publication failed, or the stored row no longer forms an envelope, and the failure is committed. |
| `ClaimLost` | The row no longer carried this claim's token, normally because another dispatcher claimed it. This attempt recorded nothing, whether the publication succeeded or failed. |
| An exception | The call confirms no outcome ([what to do](outbox-recovery.md#accounting-and-completion-faults-supervision)). One can be recorded all the same, as when [your logger throws](outbox-recovery.md#what-is-counted). |

Nothing retries inside a call. Call again in a loop of your own, or use the [hosted
worker](../Gloaming.Messaging.Hosting/README.md), which dispatches one message at a time unless you give it a
batch size.

### The time a publication has

The publisher's token is cancelled after three quarters of `LeaseDuration`, counted from before the claim,
so that the outcome can be recorded before another dispatcher may claim the message. An
`OperationCanceledException` that the publisher throws then is recorded as a failure with a
`TimeoutException`; another exception is recorded as it is.

`LeaseDuration` is at most 30 days, `MessagingStorageRules.MaxLeaseDuration`. A longer one throws
`ArgumentOutOfRangeException` when the dispatcher is registered or constructed.

A publisher that ignores its token isn't stopped. When it outlasts the lease and another dispatcher claims
the message, the message can be published twice and the first result is `ClaimLost`. Give the transport a
deadline well below three quarters of the lease. The [Delivery
sample](../samples/Delivery/README.md#guarantees-and-limits) has a lease of 30 seconds and a deadline of
five.

### Dispatch a batch

`DispatchBatchAsync(connection, batchSize, ct)` claims up to `batchSize` messages, from 1 through 1,000, in
one transaction. It suits a transport that takes time to confirm each message: the calls to your publisher
overlap, so the batch waits about as long as its slowest message takes. It never waits for more messages.

```csharp
OutboxBatchResult result = await dispatcher.DispatchBatchAsync(connection, 100, cancellationToken);
```

1. A transaction claims the messages in queue order. They share a lease token and publication
   deadline. The claim sets each message's expiry by the database clock.
2. The dispatcher starts the calls in claim order. It waits for all calls to end or for the
   publisher's token to be cancelled.
3. For the calls that have ended, it commits completions together, then records failures together
   in a separate transaction. It skips each empty group. It waits for all remaining calls to end
   and repeats this step for them. The [failure policy](outbox-recovery.md#consumer-failure-policy)
   decides on each publication failure. Unreadable envelopes go straight to dead letters.

`OutboxBatchResult` counts the messages by outcome: `Published`, `FailuresRecorded` and `ClaimsLost` mean
what the results above mean for one message. `Claimed` is their sum. Zero means that no message
could be claimed.

**Use a batch only when the publisher supports overlapping calls on the same instance.**
The publisher must use a separate connection from the dispatcher. Check the broker client's
concurrency rules. A publisher that shares an EF context between calls requires
`DispatchNextAsync`.

Choose the size by the lease:

- **The time is shared.** All messages of a batch have the same three quarters of one lease, so choose a
  size that the broker accepts well within it. Start with 100 or less, and lengthen the lease before you go
  higher. A publisher that blocks its thread makes the calls run one after another, and the last messages can
  then run out of time.
- **A crash can repeat several publications.** Messages whose completions did not commit become
  eligible again when their leases expire.
- **The payloads are in memory together.**
- **The messages are leased together.** `Leased` in the [backlog](outbox-observability.md) can reach the
  number of dispatchers times the batch size.
- **Mixed routes wait for each other.** A slow route can delay other messages. Give it a dispatcher
  of its own.

A call that blocks before returning a task can hold up the whole batch. A task that never ends
keeps the batch waiting, even after cancellation. Calls still running when the dispatcher takes
its first set of outcomes wait for one another, so their leases can expire together.

The order in which calls start promises no order at the receiver, even for one key.

The hosted worker dispatches batches when you pass it a size, and
[pauses](../Gloaming.Messaging.Hosting/README.md#dispatch-in-batches) after one that published nothing and
recorded a failure:

```csharp
services.AddOutboxWorker<OrdersDbContext>(new WorkerPollingOptions(), batchSize: 100);
```

### Dispatch some routes

One outbox can hold messages for several publishers. `OutboxDispatchOptions.Routes` limits a dispatcher
to the routes that its publisher handles, on every database:

```csharp
services.AddPostgresOutboxDispatcher<SalesDbContext, InventoryPublisher>(
    SalesDbContext.Outbox,
    new()
    {
        Routes = new OutboxRoutes.Only(["inventory.reserve-stock", "inventory.release-reservation"]),
    });
```

- A service container holds one dispatcher per store, so run each publisher in a container of its own, such
  as a separate worker process, or construct the dispatchers yourself.
- `OutboxRoutes.Every`, the default, claims every route. `OutboxRoutes.Only` throws `ArgumentException` for
  an empty list, because a list that came out empty by mistake must not claim everything. The keys follow
  the [key rule](../Gloaming.Messaging/README.md#shared-storage-rules), are compared exactly, and are copied
  when you construct the selection.
- Messages of other routes stay untouched, so a message whose route no dispatcher claims waits forever.
  Watch the [backlog](outbox-observability.md) of every route.
- On PostgreSQL and SQL Server, dispatchers of different routes work at the same time. On SQLite they wait
  for the one write lock, so run [one dispatcher per
  database](../Gloaming.Messaging.Sqlite/README.md#limits).
- This limits what a dispatcher claims, not what its login may read or change.

## Your publisher

`IMessagePublisher` returns only when the transport has accepted the message
([contract](../Gloaming.Messaging/README.md#envelopes)). Routes, connections, confirmations and credentials
are yours. `Published` doesn't say that the receiver has processed the message.

A publisher can hand the message to another database instead of a broker. It then commits the receiver's
inbox intake before it returns. Recording the completion can still fail afterwards, so the receiver gets the
message again and must drop the repeat.

## Guarantees and authority

A message is delivered at least once, as long as dispatch keeps running, the transport accepts it and its
row is kept. The lease token protects the row, not effects outside the database, so a receiver must expect
repeats.

Dispatch reads and changes the messages of every tenant in the table, and takes no authority from a payload.
Restrict who runs it, and give its login only [the grants it
needs](outbox-recovery.md#schema-grants-and-deployment). The family README lists what [isn't
supported](../README.md#not-supported).
