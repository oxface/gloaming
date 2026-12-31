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
- **`Admit(message)` makes the size check alone,** and stores nothing. Call it first when you write with SQL
  before you enqueue and want a refusal before those writes; a workflow does. When you implement
  `IOutbox<TStore>` yourself, `Admit` accepts every message unless you write it, so an outbox that wraps
  another one passes the call on.

## Dispatch

`DispatchAsync(connection, batchSize, ct)` takes an open connection without a transaction and begins its own
short transactions on it. It never opens or closes the connection. Each call handles at most `batchSize`
messages, from 1 through 1,000:

```csharp
OutboxDispatchResult result = await dispatcher.DispatchAsync(connection, batchSize: 1, cancellationToken);
```

1. It claims the eligible messages in one transaction and commits the claim: a new lease token, a lease that
   expires by the database's clock, and one more attempt for each. It never waits for more messages.
   Competing dispatchers don't get a message whose lease is live. The message that has been available longest
   comes first, then the one queued first. This is a preference, not an order you can rely on.
2. It calls your publisher once for each message, outside any transaction, so it holds no lock during network
   work. The calls start in the order of the claim and overlap when the size is above 1. The dispatcher waits
   for all of them to end, or for the publisher's token to be cancelled.
3. For the calls that have ended, it commits the completions together, then the failures together in a
   separate transaction, and skips an empty group. It waits for all remaining calls to end and repeats this
   step for them. The [failure policy](outbox-recovery.md#consumer-failure-policy) decides on each
   publication failure. A stored row that no longer forms an envelope goes straight to the dead letters.

An outcome is recorded only if the row still carries the claim's lease token. Every claim writes a new token,
so a slow publisher can't change what a later claim did. A lease that has expired still records the outcome
when nobody has claimed the message again.

`OutboxDispatchResult` counts the messages by outcome:

| Count | Meaning |
| --- | --- |
| `Published` | The publisher returned, and the completion is committed. |
| `FailuresRecorded` | The publication failed, or the stored row no longer forms an envelope, and the failure is committed. |
| `ClaimsLost` | The row no longer carried this claim's token, normally because another dispatcher claimed it. This attempt recorded nothing, whether the publication succeeded or failed. |
| `Claimed` | The sum of the three. Zero means that nothing could be claimed at that moment. Messages can still wait for a later time, or be leased. |

When the call throws, it has no result, and what each message's outcome is depends on [the
exception](outbox-recovery.md#accounting-and-completion-faults-supervision). An outcome can be recorded all
the same, as when [your logger throws](outbox-recovery.md#what-is-counted).

Nothing retries inside a call. Call again in a loop of your own, or use the [hosted
worker](../Gloaming.Messaging.Hosting/README.md), which dispatches one message at a time unless you give it a
batch size.

### The time a publication has

The publisher's token is cancelled after three quarters of `LeaseDuration`, counted from before the claim,
so that the outcome can be recorded before another dispatcher may claim the message. When the publisher then
throws an `OperationCanceledException`, or an exception that is or contains a `DbException`, the failure
policy receives a `TimeoutException` with that exception inside. A driver can report a cancelled statement as
a `DbException`, as SqlClient does, so a database error with another cause becomes a `TimeoutException` too
when it arrives that late: read the inner exception to tell them apart. Any other exception reaches the policy
as it is. When you have cancelled the dispatch as well, these same exceptions count as [your
cancellation](outbox-recovery.md#what-is-counted) and not as a timeout.

`LeaseDuration` is at most 30 days, `MessagingStorageRules.MaxLeaseDuration`. A longer one throws
`ArgumentOutOfRangeException` when the dispatcher is registered or constructed.

A publisher that ignores its token isn't stopped. When it outlasts the lease and another dispatcher claims
the message, the message can be published twice, and the first dispatch counts it in `ClaimsLost`. Give the
transport a deadline well below three quarters of the lease. The [Delivery
sample](../samples/Delivery/README.md#guarantees-and-limits) has a lease of 30 seconds and a deadline of
five.

### The batch size

A dispatch whose publications all succeed costs two commits, the claim and the completions, whatever its
size. A larger size also suits a transport that takes time to confirm each message: the calls to your
publisher overlap, so the dispatch waits about as long as its slowest message takes.

**Use a size above 1 only when the publisher supports overlapping calls on the same instance.** The
publisher must then use another connection than the dispatcher. Check the broker client's concurrency rules.
A publisher that shares an EF context between calls requires a size of 1.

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
keeps the dispatch waiting, even after cancellation. Calls still running when the dispatcher takes
its first set of outcomes wait for one another, so their leases can expire together.

The order in which calls start promises no order at the receiver, even for one key.

The hosted worker takes the size at registration, and
[pauses](../Gloaming.Messaging.Hosting/README.md#the-batch-size) after a dispatch of more than one that
published nothing and recorded a failure:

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
