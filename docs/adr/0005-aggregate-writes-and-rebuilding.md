# 0005: Aggregate writes and rebuilding

Date: 2026-10-06. Status: Implemented.

## Context

Every event-sourced append repeats technical work (header, version, timestamp, identity and payload
lifetime) that a configured store can own, while the module keeps its domain state, events, evolution and
decisions. Commands need the current state to decide, and EF queries need it stored. A main state that is
updated asynchronously can lag behind the stream, and a transaction alone doesn't ensure that the state was
written with the events. Derived state sometimes needs repair from its events while writers stay online, as
one bounded operation with a definite outcome.

## Decision

### An aggregate core without a database driver

`Gloaming.EventSourcing` references only `Gloaming.AdoNet`, for the committed event feed. It holds the
write contract of an aggregate, an optional base class, and the contracts of the store and the rebuilder,
whose signatures name no storage type. Application code that loads, decides and appends needs to reference
only the [core](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md). Domain operations,
evolution and the check of a new state stay with the consumer. Loading creates no pending events and asks
no current business rule, so an event that was accepted once still loads after a rule changes.

### Appends staged on the caller's context

The `EventStore` of `Gloaming.EventSourcing.EntityFrameworkCore` stages the header, the events and the
state on the caller's context, and the caller begins the transaction, saves and commits. The library assigns
the event IDs, positions, version, concurrency stamp and one time per append, which never goes back within
a stream. The consumer's mappings encode and decode the domain types. Reading history and rebuilding are
separate operations and never a hidden repair on a load or a write. The
[package README](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md)
defines the public surface, and [0034](0034-durable-json-admission.md) which payloads are accepted. There is
no transaction wrapper and no discovery of events at run time.

### Required main inline state

A store with inline state keeps one state row for each stream, with the version that it represents. An
append stages the events, the header and that state at the same version, so one save and one commit decide
all three. This holds for the writes of Gloaming's stores and rebuilders, when every store that writes a
stream family configures the same inline state. A direct edit through EF, SQL or another writer is not
stopped: a save guard would protect only against the consumer's own code
([library test](../conventions/library-design.md#library-test), question 3).

Loading for writing requires the state to match the header exactly, and otherwise fails. It never catches
up, replays or repairs. The two rows are read in one statement, which under SQL Server's locking read
committed is still not one snapshot, so a pair whose versions disagree is read again before it counts as
damaged. A raw store without inline state loads from the events. Secondary and multi-stream projections
need a contract of their own ([0028](0028-committed-feed-and-projection-generations.md)).

### Optimistic conflicts through a header stamp

The header carries a `ConcurrencyStamp` beside its version, and every append and every repair changes it. A
repair keeps the version, so only the stamp lets it invalidate a writer that has decided from the old state.
Of two operations that loaded the same header, the one that saves second fails at its save, unless SQL Server
ends either of them first as a deadlock victim.

`EventStreamConflicts` tells such a lost race from other failures without the names of constraints. Only
Npgsql reports a unique violation by SQLSTATE, so on SQL Server the consumer passes the driver's rule, and
the package references no provider. Serialization failures and deadlocks are not stream conflicts. A command
whose expected version the stream doesn't have fails with the core's `StreamVersionMismatchException` and
never with an EF exception, so a retry on lost races doesn't repeat it.

Rejected: a lock that writers and repairs take before they read, in a provider package with prepared append
handles. It could not undo bad commands that are committed or fence writers that ignore it, while the stamp
rejects stale decisions and repairs at the save without a provider package or a second phase. A consumer
that needs exclusion adds its own.

### Rebuilding inside the caller's transaction

The store and the rebuilder are independent roles, and neither needs the other. A rebuild checks the whole
history up to the header, replays it with the consumer's evolution, and inserts or replaces the state row
without decoding the old body, which can be the damaged part. It runs in the caller's open transaction, and
the caller commits.

The rebuild saves by itself, so that nothing runs between staging a repair and saving it. It therefore
requires a context that tracks nothing, because its save would write everything else as well.

### Regeneration execution

`AggregateRegenerator<TAggregate,TContext>` runs a rebuild as one complete operation, with its own scope,
transaction and commit. The consumer's `IServiceScopeFactory` is where a tenant or another context is
established before the database is resolved, so the operation needs no callback and no tenant or actor type.

- **Gloaming itself retries only a lost stream race in the attempt's own context**, within the consumer's
  number of attempts and delay. Repeating anything else would hide damage or a failure that needs a decision.
  When the consumer configured a retrying execution strategy on the context, each attempt runs inside it, and
  the strategy decides which failures it repeats. A commit that is not acknowledged is never repeated.
- **The result has three outcomes** (completed, not found, conflict), and every other failure is thrown, as
  other asynchronous .NET operations do. A caller that checks only for completion can't lose one.
- **The commit doesn't take the caller's token**, so that a cancellation never leaves its outcome in doubt.
  A commit that isn't acknowledged throws `CommitNotConfirmedException` and is not repeated.
- **A cleanup failure never hides an acknowledged commit**, whose result carries it, or the operation's own
  failure. When nothing was committed, it is thrown.

The [maintenance guide](../../src/Gloaming.EventSourcing/docs/maintenance.md#regenerate-one-stream) states
the refusals, outcomes and exceptions. No hosted service, scheduler, queue or lease is added.

## Consequences and limits

- Aggregate writes pay for keeping the state current; in return ordinary reads query it with EF. A module
  that stores only state needs no event-sourcing dependency.
- After a failed save or a rollback the consumer discards the context and the aggregate, loads and decides
  again. The store retries nothing and doesn't reset pending events.
- States, events and evolution must be free of side effects, because a candidate is computed before it is
  accepted and a replay repeats the computation.
- The stamp doesn't undo bad commands that are committed, and doesn't fence writers that bypass the store. A
  regeneration repairs no bad event, and continuous writes can use up its attempts.
- A replay holds the whole history of the stream in memory, and the consumer's evolution isn't interrupted
  by a cancellation.
- Competing writers and retries are proven on PostgreSQL and SQL Server only, because SQLite has one writer
  at a time ([database support](../compatibility.md#database-support)).
- Scheduling, the choice of streams to regenerate, the rollout of changed evolution, upcasting and
  secondary projections are the consumer's or have contracts of their own.
