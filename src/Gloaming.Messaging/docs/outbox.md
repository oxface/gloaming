# Outbox enqueue and dispatch

The outbox commits a module's outgoing work with its business changes and publishes it later,
outside that transaction. The roles are `IOutbox<TStore>` and `IOutboxDispatcher<TStore>`
([role contracts](../Gloaming.Messaging/README.md#role-contracts)). The
[PostgreSQL](../Gloaming.Messaging.Postgres/README.md),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md) storage packages implement them, each from EF or
plain ADO.NET; each package README states its tables, locking and what differs on its database.
Failure policy, dead letters and supervision are in [outbox recovery](outbox-recovery.md).

## Enqueue

Each module creates its outbox table in its own migrations, from its storage package's DDL or from
the EF mapping for [PostgreSQL](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md),
[SQL Server](../Gloaming.Messaging.EntityFrameworkCore.SqlServer/README.md) or
[SQLite](../Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md).
Enqueue inserts the row at once with SQL on the transaction the caller passes; no change tracker,
registry, EF mapping or save guard is involved. An EF caller begins the transaction through its
context, so EF's transaction interceptors run, and passes `GetDbTransaction()`:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
// Decide and change business state using native concurrency predicates.
await outbox.EnqueueAsync(transaction.GetDbTransaction(), message, cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

The row is written before the caller's other writes are saved. Commit only when every write in
the transaction succeeded: a caller that catches a failed save and commits anyway commits the
message without the business change.

Enqueue preserves the caller's isolation level. ReadCommitted is the sample baseline;
RepeatableRead and Serializable producers keep their native serialization errors (including
Npgsql's transient-failure wrapper), and the consumer retries the whole decision in a fresh
context when appropriate. No package escalates isolation or supplies a universal transaction
scope. Several DbContexts coordinate only through an explicitly shared native connection and
transaction; the outbox enqueues on the one transaction it receives. Atomicity does not replace
the concurrency predicates that protect business decisions. An event-sourced module enqueues
explicitly beside its appended events; rebuild and replay publish nothing.

## Dispatch

`DispatchNextAsync(connection, ct)` takes an open connection with no transaction on it and begins
its own short transactions there. It never opens, closes or disposes the connection. Each call:

1. Claims one eligible message and commits a fresh lease token, a database-clock lease expiry and
   the Attempts and Revision increments before publication. Competing dispatchers skip a claimed
   row; each storage package states its own locking. Selection is best effort by available time,
   queued time and message ID, optionally restricted to [selected routes](route-selection.md). It
   is not FIFO.
2. Rebuilds the envelope through current admission and calls the publisher outside any
   transaction, holding no row lock during network work.
3. Records completion, or a failure observation, in another short transaction that requires the
   claim's lease token. Every claim writes a fresh token, so a stale publisher cannot complete or
   defer a successor's claim. Expiry only permits a successor: an expired lease that nobody has
   claimed again still records the outcome.

The dispatcher cancels the publisher's token after three quarters of `LeaseDuration`, measured
from before the claim. If the publisher throws `OperationCanceledException` on that budget and the
caller has not cancelled, the dispatcher records a `TimeoutException` as a publication failure.
The remaining quarter leaves time to record the outcome before the row can be claimed again.
Cancellation cannot stop a publisher that ignores its token; if it outlasts the lease and a
successor claims the row, its result is `ClaimLost` and the successor may publish again. Give the
transport client a deadline well below three quarters of the lease; the
[Delivery sample](../samples/Delivery/README.md#guarantees-and-limits) pairs a 30-second lease
with a five-second publication deadline.

| Result | Meaning |
| --- | --- |
| `NoWork` | No row was claimable at that moment. It does not mean the backlog is empty. |
| `Published` | The transport accepted the message and the fenced completion committed. |
| `FailureRecorded` | A publication or envelope-rebuild failure was recorded under the claim's fence. |
| `ClaimLost` | The row no longer carried the claim's lease token, normally because a successor claimed it, so this attempt recorded nothing, whether publication returned or failed. It can follow acceptance. |
| An exception | No durable outcome is known. |

There is no hidden producer or transport retry. [Outbox recovery](outbox-recovery.md) states how
publisher and rebuild failures are recorded, the policy, the counts, the unconfirmed-outcome
exceptions and operator redrive. `OutboxDispatchOptions` are admitted by
[`MessagingStorageRules`](../Gloaming.Messaging/README.md#shared-storage-rules).

## Publishers and transports

`IMessagePublisher` returns only after its documented acceptance condition
([envelopes and publisher](../Gloaming.Messaging/README.md)). Routes, connection lifetime,
confirmations, acknowledgements, startup, scaling and permissions are consumer code. A successful
dispatch does not prove that the receiver's business processing completed.

A publisher may hand the message to another database as its transport. It must then commit the
receiving intake before returning acceptance; the sender can still fail to record completion and
repeat the delivery, so the receiver still deduplicates. No database-handoff runtime is supplied.

## Authority and guarantees

Dispatch is privileged table-wide SQL across owners. It does not impersonate each tenant, rebind
tenancy per message or infer trust from the payload. Restrict who runs it and grant the dispatch
login only what it needs ([grants](outbox-recovery.md#schema-grants-and-deployment)).

Delivery is at least once while dispatch continues, the transport accepts and the rows are
retained; duplicate effects are the receiver's to suppress. Lease fencing protects database
completion, not external effects. Wholesale's
[Sales command publisher](../../../samples/Wholesale/Worker/Broker/SalesCommandPublisher.cs)
is an executable publisher. The [family README](../README.md#not-supported) lists what is not
supported.
