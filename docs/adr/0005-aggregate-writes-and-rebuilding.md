# 0005: Aggregate writes and rebuilding

Date: 2026-10-06. Status: Implemented.

## Context

Every event-sourced append repeats technical work (header, version, timestamp, identity, payload
lifetime) that a configured store can own while the module keeps domain state, facts, evolution
and decision policy. Commands need current state for eligibility and native EF reads need it
persisted; an asynchronously updated main state could lag the stream, and a transaction makes
included writes atomic without ensuring the state was included. Derived state sometimes needs
repair from history while writers stay online, as one bounded operation with a definite outcome.

## Decision

### Package-free aggregate core

`Gloaming.EventSourcing` has no EF, JSON, codec, tenancy, hosting or module dependency.
`IEventSourcedAggregate<TEvent>` is the write contract: Id, captured ExpectedVersion, proposed
Version and ordered PendingEvents. Inheriting `EventSourcedAggregate<TState,TEvent>` is optional;
it keeps the captured version and accepts a complete candidate and its pending facts atomically.
Historical initialization creates no pending facts and runs no current decision policy.
`ApplyChanges` mutates bookkeeping; `Evolve` computes the whole batch's state. Domain operations,
`Evolve` and candidate policy stay in the consumer. The core also holds the storage-neutral
`IEventStore<TAggregate>` and `IAggregateRebuilder<TAggregate>` contracts and result records,
whose signatures name no storage type, so application code that loads, decides and appends
depends on the [core](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md) only.

### Native append with direct staging

`Gloaming.EventSourcing.EntityFrameworkCore` provides a configured `EventStore` that stages the
header, event envelopes and required state directly on the caller's context. It assigns event
GUIDs, contiguous positions, the version and a new concurrency stamp, and takes one UTC time per
batch from the configured clock, clamped to the stream's last append time when the writer's
clock trails it, so recorded times never decrease within a stream. It owns payload lifetime and
validates complete mapped keys and the native lifecycle; consumer mappings supply domain
encoding and reconstruction. The caller begins the native transaction, saves and commits or
rolls back. History reading and rebuilding are separately selected operations, never an implicit
repair on write or load. [Durable JSON admission](0034-durable-json-admission.md) owns payload
admission. The
[package contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md)
defines the public surface; there is no transaction wrapper or event-discovery runtime.

### Required main inline state

A stream written as an aggregate has exactly one main inline state, carrying the version it
represents. `AppendAsync` stages the accepted events, the header and that state at the same
version for one consumer-owned native save and transaction; any failure rolls back all three.
That holds for the writes the store and the rebuilder make when every store that writes a stream
family configures the same inline state; a store of that family without it appends and leaves the
state behind. No save guard is registered: a save
is an ordinary EF save, and a direct EF edit of a stream, event or state row, like raw SQL or
another writer, is not stopped at save. Such a guard would protect only against the consumer's
own code ([library test](../conventions/library-design.md#library-test), question 3). Loading
for writing reads the filtered header and its state together and requires the state to match
the head exactly. One statement reads one snapshot on PostgreSQL and on SQL Server with
`READ_COMMITTED_SNAPSHOT` on, but not under SQL Server's locking read committed, its default,
where it can read the header before an append commits and the state after. So a pair whose
versions disagree is read again, until a read finds them equal or two reads observe the same
header version and stamp and the same state version; a healthy load issues one statement. State
that is missing, behind or ahead in such a repeated observation, or at another recorded time,
fails the load with `InvalidDataException`; loading never catches up, replays, repairs or
republishes historical effects. Raw streams and history utilities need no inline state.
Secondary inline, asynchronous and multi-stream projections need their own contract; the
committed feed is a separate record ([0028](0028-committed-feed-and-projection-generations.md)).

### Optimistic conflicts through a header stamp

The header carries an application-managed Guid `ConcurrencyStamp` beside the native `Version`
token. Every append and repair changes the stamp; repair keeps facts, version and recorded
times. EF keeps the observed original tokens in its UPDATE predicates, so a same-version repair
invalidates a stale writer's decision, an append invalidates a repair that has read but not
saved, and one of competing repairs wins. Operations that both load before either saves
overlap, and the loser fails at save. With `READ_COMMITTED_SNAPSHOT` off on SQL Server, a
load that starts after another writer saved waits for that writer's open transaction and reads
what it committed, so that later operation doesn't lose; SQL Server may also end one of two
interleaved operations as a deadlock victim (error 1205), a transient failure for the caller's
retry policy. `EventStreamConflicts.IsStreamConflict` recognizes a lost race (a stale token, or
a unique violation naming only stream rows) without constraint names. It recognizes a unique
violation by SQLSTATE `23505`, which Npgsql reports and SqlClient and Microsoft.Data.Sqlite
don't; on SQL Server the consumer passes the driver's rule as an `IUniqueViolationClassifier`,
so the package references no provider (SQLite's single writer prevents the race).
Serialization failures and deadlocks are not stream conflicts. A command whose expected version
the stream doesn't have fails before any save with the core's `StreamVersionMismatchException`
(the expected version, and the actual one or none when the stream doesn't exist), never an EF
exception, so it is not a lost race and an EF concurrency retry doesn't repeat it.

Cooperative pre-read admission (an advisory-lock gate in a provider package, with prepared
append handles) is rejected: a gate still could not undo committed bad commands or fence writers
outside the contract, while optimistic conflicts reject stale decisions and repairs at save with
no provider package or two-phase API. Consumers needing exclusion add their own.

### Rebuilding inside the caller's transaction

Writing and maintenance are independent scoped roles: the store needs no history reader and the
rebuilder no store. The rebuilder validates the complete observed prefix, reconstructs the
aggregate with consumer effect-free evolution, inserts missing state or overwrites the observed
row (without decoding a corrupt body) and saves its own repair inside the caller's transaction,
which the caller commits. It requires a transaction begun through the context and a context that
tracks nothing. Header and state are read as for loading for writing, so state ahead of its
header in a repeated observation is corruption and fails with `InvalidDataException`.

The rebuild owns its save so that nothing runs between staging a repair and saving it. It starts
from an empty tracker and stages only the header and state; anything consumer code or save hooks
add before the save joins it unchecked.

### Regeneration execution

An explicit call to `AggregateRegenerator<TAggregate,TContext>` executes one complete operation
over the provided rebuilder. Each attempt creates a fresh scope, resolves `TContext` and the
rebuilder, which must use that context, rejects an ambient transaction and a context that isn't
fresh (it tracks something, has a transaction or is enlisted in one, or its connection is open,
which can hold a transaction begun as SQL text that EF doesn't know of), begins a native transaction
requesting read committed (SQLite runs it serializable and reports
so), rebuilds, commits only that transaction and disposes. Its one dependency,
`IServiceScopeFactory`, is where a consumer establishes authorized immutable context before native
dependencies resolve and disposes a scope it fails to initialize; no initialization callback or
actor, tenant or module Contract is needed.

Only a rebuild save that `EventStreamConflicts` classifies as a lost stream race, with every
entry in the attempt's own context, is retried, within the consumer's attempt budget and fixed
delay. State ahead of its header, concurrency in another context, serialization failure,
deadlock and unrelated constraints are terminal. A lost insert of missing state is recognized
through `AggregateRegenerationOptions.UniqueViolations`, the database's unique-violation rule.
Left unset, only SQLSTATE `23505` counts, so on SQL Server, whose SqlClient reports no SQLSTATE,
such an attempt fails unretried.

The outcome (Completed, NotFound or Conflict, with attempts and, once completed, the captured
head) is returned after cleanup and is the only progress report; consumers format it. Every other
failure and cancellation is thrown after cleanup, as other asynchronous .NET operations do, so a
caller that checks only for Completed cannot lose one. Cancellation requested before the rebuild
ends is thrown even when the attempt would commit nothing. The commit itself does not take the
caller's token, so cancellation never leaves its outcome in doubt; an acknowledgment failure
throws `CommitNotConfirmedException` and is never retried. A cleanup
failure ends retries: beside an acknowledged commit the Completed result carries it, it never
replaces the operation's own failure, and it is thrown when nothing was committed. Restart replays
retained history, with no external effects or resumable checkpoint. No provider, hosted service,
scheduler, queue, lease or transaction adoption is added.

## Consequences and limits

Adoption costs the core plus the EF package, which directly references that core,
`Gloaming.EntityFrameworkCore`, Events.History, `Gloaming.Json` and EF Core Relational but no
database provider, and uses no save coordinator. Facts
and state hold no persistence payload type; reducers stay in modules, view shapes keep their own,
business Contracts and policy stay local, and state-stored adopters need no event-sourcing
dependency. Ordinary reads query current main state with native EF;
aggregate writes pay for synchronous state upkeep.

Appends, inline state, rebuilding and its save, regeneration and registration are proven
on PostgreSQL, SQL Server and SQLite, SQL Server with `READ_COMMITTED_SNAPSHOT` both on and off;
competing writers, conflict classification and retries only on PostgreSQL and SQL Server, as
SQLite admits one writer at a time. The
[database support](../compatibility.md#database-support) table lists each database's gaps.

Consumers keep immutable, effect-free state, facts and evolution (required for candidate
atomicity and deterministic replay), state-body validation, tenant and key admission, the final
save, commit and rollback, and retry policy. After a persistence failure or rollback they
dispose the context and aggregate, reload and decide again; there is no pending reset, automatic
retry, ambiguous-commit reconciliation or side-effect rollback. Regeneration target selection and
admission, retry values, presentation, scheduling, reducer rollout, pause or drain windows and
any operational exclusion are theirs; continuous writes can exhaust retries.

The stamp neither undoes committed bad commands nor fences writers that bypass the store (direct
EF edits, raw SQL, bulk updates, external writers), and regeneration repairs no bad retained
facts. Replay materializes the full prefix in
memory and runs synchronous evolution uninterrupted, cancellable only at IO and stage boundaries;
no large-stream, latency or mixed-version rollout guarantee follows. Scheduling, scaling,
upcasting and secondary projection workers are separate selections with their own contracts.
