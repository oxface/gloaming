# Native EF event stores and aggregate rebuilding

The package references the package-free EventSourcing core, Events.History integrity checks,
Gloaming.Json payload admission, Gloaming.EntityFrameworkCore for its check of the caller's
transaction, and EF Core Relational and DI abstractions. It uses no save coordinator and references
no database provider, tenancy, business Contracts or event codec. PostgreSQL, SQL Server and SQLite
are the verified runtimes; the [database support
table](../../../docs/compatibility.md#database-support) states each database's limits, among them
that the single-argument `EventStreamConflicts.IsStreamConflict` recognizes a lost insert only
through `DbException.SqlState`, which SqlClient leaves null, so SQL Server needs an
`IUniqueViolationClassifier`.

## Model and save boundary

Implement IEventStreamRecord on the header, including its application-managed Guid
ConcurrencyStamp. Use the supplied StoredEventRecord or your own IStoredEventRecord envelope.
ConfigureEventSourcingStorage<TStreamRecord,TStoredEventRecord>() maps headers, envelopes, the complete
PK/FK, unique per-stream positions and native Version/ConcurrencyStamp concurrency tokens.
An overload accepts native composite key expressions for tenant-owned rows. Configure each event row
type one way per model: a later call for it must give the same header row type, equal options and the
same key properties, or it throws InvalidOperationException while the model is built. Two event row
types can share a header row type; their calls must give the same streams table, schema and header
key. A context that builds on another passes its tables, schema and budget to that one call.
Configure payload as JSONB in your PostgreSQL consumer. JsonElement is the durable envelope payload,
not the shape of a domain event: heterogeneous concrete event types serialize into separate
envelopes. The library admits and clones payloads before tracking (see
[payload admission](#payload-admission)); consumers select aliases, schemas and decoding.

Map one IInlineStateRecord row per complete stream key, its Version as a native concurrency
token, and its RecordedAt. The row's primary key is its foreign key to the complete stream primary
key; you choose those property names, and the library fills them from the header through the
native model. The store and the rebuilder check that mapping when they bind the row type.
Nothing is registered with the
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md): an append or a rebuild is saved
by an ordinary EF save, and the library runs no code inside it.

The library keeps stream, event and state rows consistent for the writes it makes, through
`AppendAsync` and `RebuildAsync`, when every store that writes a stream family configures the same
inline state; a store of that family without it appends and leaves the state behind. It doesn't
stop other writes: an entity the consumer's code
adds, edits or deletes directly through EF, raw SQL, a bulk update or another writer. State left
missing, behind or ahead of its header, or with a recorded time that differs from the header's,
fails the next `GetForWritingAsync` with InvalidDataException; a rebuild repairs all of these
except state ahead of its header. Body semantics remain consumer-owned.
DbSet properties and context markers are unnecessary; native Set<T>() and Entry(instance) work.
Use ordinary independent single-table rows with mapped unconverted CLR keys.

### Do not hide a stream from its store

A query filter on the header also applies to the store. A stream that the filter hides, such as an
archived one, loads as missing. Creating it then violates the header's key,
`IsStreamConflict` returns true, and "reload and decide again"
[repeats without end](../tests/EventSourcingPostgres.Tests/HiddenStreamTests.cs).
Filter archived streams in your read queries instead, and let the aggregate refuse the command. An
inline state store gives the aggregate only its state row, so record the archiving as an event. A raw
store can also pass a header column to the aggregate in `LoadAggregateAsync`.

## Writing

Derive a typed module store from one of two base classes. Both implement the core's
`IEventStore<TAggregate>`; application code can depend on that interface without referencing this
package.

| Store | Base class | How it loads |
| --- | --- | --- |
| Inline state store | `InlineStateEventStore<TAggregate,TEvent,TStreamRecord,TStoredEventRecord,TInlineStateRecord>` | From one state row per stream, which every append writes |
| Raw store | `EventStore<TAggregate,TEvent,TStreamRecord,TStoredEventRecord>` | From the stream's events, in the store's own `LoadAggregateAsync` |

Each constructor passes the module's concrete DbContext, EventRecordMapping and TimeProvider.
CreateStream supplies ownership and consumer-specific fields; the library assigns identity,
stream type, event positions, GUIDs, UTC batch time, version and concurrency stamp.

An inline state store also passes its AggregateStateMapping, which converts row to aggregate and
aggregate to a fresh detached row. The library fills the row's complete key/version/time and
preserves EF's original header and state tokens:

~~~csharp
public sealed class LedgerStore(LedgerDatabase database, TimeProvider clock)
    : InlineStateEventStore<Ledger, Movement, LedgerStream, StoredEventRecord, BalanceRow>(
        database, new LedgerEventMapping(), new LedgerStateMapping(), clock)
{
    protected override LedgerStream CreateStream(Guid id) => new();
}
~~~

A raw store has no state row. It can read its events through the
[bounded history reader](#bounded-event-history) and fold them:

~~~csharp
public sealed class RawLedgerStore(
    LedgerDatabase database,
    IEventHistoryReader<Movement, LedgerStream> history,
    TimeProvider clock)
    : EventStore<Ledger, Movement, LedgerStream, StoredEventRecord>(
        database, new LedgerEventMapping(), clock)
{
    protected override LedgerStream CreateStream(Guid id) => new();

    protected override async Task<Ledger> LoadAggregateAsync(
        LedgerStream stream, CancellationToken cancellationToken)
    {
        var events = await history.ReadAsync(stream, cancellationToken: cancellationToken);
        return new(stream.Id, stream.Version, Ledger.Fold(events.Select(item => item.Event)));
    }
}
~~~

A store written for 0.3.0 that calls `ConfigureInlineState` changes its base class to
`InlineStateEventStore`, names its state row type as the fifth type argument, passes the mapping to
the base constructor between the event mapping and the TimeProvider, and removes the call. A raw
store that overrides `LoadAggregateAsync` changes nothing; one that doesn't must now implement it.
No stored data changes.

Either store is used the same way:

~~~csharp
await using var transaction = await database.Database.BeginTransactionAsync(token);
var aggregate = await store.GetForWritingAsync(id, expectedVersion, token);
aggregate ??= StockPositionAggregate.Create(openRequest);
aggregate.Receive(receipts);
await store.AppendAsync(aggregate, token);
await database.SaveChangesAsync(token);
await transaction.CommitAsync(token);
~~~

The transaction can also be one that you began yourself on the context's own connection and gave to
the context with `Database.UseTransactionAsync`; commit it [where you began it](../tests/EventSourcingSqlite.Tests/AdoptedTransactionTests.cs).

In an inline state store, GetForWritingAsync captures a filtered header and its inline state in one
statement, read again while their versions disagree until the observation repeats. The state must
exactly match the head and recorded time, and no automatic catch-up or replay happens on this path.
A raw store reads the filtered header and then calls its LoadAggregateAsync, whose aggregate must be
at the header's version. Missing streams return null. Eligibility, reducers, accepted
events and business validation stay in the aggregate/consumer. AppendAsync encodes the entire
batch and any inline state before
changing tracked rows, then advances the header and adds envelopes and, in an inline state store,
the updated state.
One append per observation/context is supported. Empty/rejected decisions need no append.
Final SaveChanges, commit/rollback and retry are consumer-owned;
[EventStreamConflicts](#classifying-a-lost-race) tells a lost race from other save failures.
When an append also produces a message, a PostgreSQL caller can enqueue through
[Gloaming.Messaging.Postgres](../../Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#with-ef)
on `transaction.GetDbTransaction()`. The outbox inserts immediately into a table the module
creates outside its EF model. Commit only after the append's save and the enqueue both succeed.

### Append time

Each append takes one UTC batch time from the store's TimeProvider (`TimeProvider.System`
unless the consumer registers another) and records it on the events, the header UpdatedAt and
any required inline state. When that time is earlier than the observed header's UpdatedAt, as
with a writer whose clock trails another writer's, the append records UpdatedAt instead, so
recorded times never decrease within a stream and skewed writers need no clock agreement. A
recorded time is the later of the writer's clock and the stream's previous append, not always
the writer's clock reading. A clock reading with another offset is converted to UTC.

Event ids are version 7 GUIDs (`Guid.CreateVersion7`) that carry the recorded time's Unix
millisecond, so on PostgreSQL and SQLite new ids land near each other in the primary key index
instead of at random positions. SQL Server orders a `uniqueidentifier` by its last six bytes
first, which are random in a version 7 id, so there they don't. They are not an order: a batch
shares one millisecond and writers of different
streams can have different clocks, so order a stream's events by StreamVersion. A version 7 id
can't carry a time before 1970-01-01 UTC. Only the recorded time counts: creating a stream with
a clock before the epoch throws InvalidOperationException before anything is tracked, while an
append to an existing stream records its later UpdatedAt and succeeds.

### Reading current state

To show current state, query the state row alone, as
[StockPositionQueries](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionQueries.cs)
does: it is one statement, and the row carries its own version and recorded time. A query that reads
the header first and then calls `InlineStateReader.ReadAsync` throws `StreamVersionMismatchException`
when an append [commits between the two](../tests/Behaviour/EventStore/StoreBehaviour.cs). The row alone does not
reveal that a stream's row is missing or behind its header; a load for writing
[refuses both](../../../samples/Wholesale/Tests/EventPersistence/AppendTests.InlineViews.cs).

InlineStateReader<TStreamRecord,TInlineStateRecord>.ReadAsync supports filtered state lookup; Validate checks an
already fetched row without another query. Consumers build Queries/Filters with native LINQ,
including mapped predicates and joins. Read queries never repair stored state.

Inline and history readers bind complete mapped key values as SQL parameters, as in native
captured-variable predicates. This lets EF reuse a query shape as key values change. Both
readers retain native query filters and no-tracking behavior.

### Changing the inline state or Evolve

A state row records its version and time, not the code that wrote it. After you change what the
state means or how `Evolve` computes it, a row written by the older code still matches its header and
is [accepted](../tests/EventSourcingSqlite.Tests/StateDefinitionTests.cs): a row you have not
regenerated, and one that an older node overwrites during a rolling deployment.

Keep a definition number inside the state body. Write it in `ToRow`, throw in `ToAggregate` for any
other number, and raise it with every such change. It protects only readers that check it, so put it
in the first version of a state, and check it as well in a query that
[reads the row alone](#reading-current-state). Do not give it a column of its own: an older writer
replaces the whole body, but leaves a column it does not map as it was.

A refused stream stays refused until it is [regenerated](#complete-regeneration-operations), which
does not read the old body. Older nodes that check the number refuse the regenerated rows, so stop
them first or accept those failures.

### Deciding from a stream you only read

This section describes read committed, the only isolation level its tests run at, on PostgreSQL and
SQL Server. An append checks the streams it writes. A stream that the transaction only loaded can
change before the commit, and the append
[still commits](../tests/Behaviour/EventStore/CompetingWriterBehaviour.cs). When a decision depends on such a
stream, update its header before you save the append, because with the PostgreSQL feed the statement
[can deadlock](../tests/EventSourcingPostgres.Tests/PostgresCompetingWriterTests.cs) with that
stream's writer after the save:

~~~csharp
Guid stamp = Guid.NewGuid();
int unchanged = await database.Set<LedgerStream>()
    .Where(row => row.Id == read.Id && row.Version == read.Version) // the complete stream key
    .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConcurrencyStamp, stamp), token);
~~~

Zero rows: the stream changed, so roll back and decide again. One row: its other writers wait for
your commit and then lose as a stream conflict. Two transactions that check each other's streams can
deadlock, and only one commits.

### Several streams in one transaction

Append every stream first and call `SaveChangesAsync` once. EF then updates the streams' rows in
[one order](../tests/Behaviour/EventStore/CompetingWriterBehaviour.cs), however you appended them. Several saves
in one transaction lock the streams in your order, and two transactions with opposite orders deadlock.
With the [PostgreSQL feed](../Gloaming.EventSourcing.Postgres/README.md#installation-and-write-cost)
a fixed order does not help: the first save holds the feed's head until commit, so a second save can
deadlock with a writer of just one of the streams.

A deadlock is not a stream conflict: `IsStreamConflict` returns false. Roll back and retry the whole
command. A handler for `DbUpdateException` alone misses some of them. Without a retry strategy, the
victim throws, from the outermost exception to the innermost:

| Deadlock victim | Exceptions |
| --- | --- |
| A save on [PostgreSQL](../tests/EventSourcingPostgres.Tests/PostgresCompetingWriterTests.cs) | `DbUpdateException`, `PostgresException` `40P01` |
| The header statement above on PostgreSQL | `PostgresException` `40P01` |
| A save on [SQL Server](../tests/EventSourcingSqlServer.IntegrationTests/SqlServerCompetingWriterTests.cs) | `InvalidOperationException`, `DbUpdateException`, `SqlException` 1205 |
| The header statement above on SQL Server | `InvalidOperationException`, `SqlException` 1205 |

On SQL Server, `EnableRetryOnFailure` removes the `InvalidOperationException` inside the strategy's
delegate. Look for the `SqlException` anywhere in the chain instead of testing the outermost type.

## Bounded event history

EventHistoryReader<TEvent,TStreamRecord,TStoredEventRecord> implements
IEventHistoryReader<TEvent,TStreamRecord>. Derive a module reader and pass its concrete DbContext
and expected stream type to the constructor. Implement DecodeEvent(record) using your event
codec or direct JSON. TEvent may be an interface spanning heterogeneous concrete event payloads;
TStoredEventRecord is their common persistence envelope. No decoder adapter or mandatory codec
package is required. Native scoped DI can alias the concrete reader through the interface.

~~~csharp
var events = await historyReader.ReadAsync(observedStream, cancellationToken: token);
var earlier = await historyReader.ReadAsync(observedStream, throughVersion: 2, cancellationToken: token);
~~~

The caller selects the stream first. ReadAsync never reloads it: the default bound is its
observed version, and an explicit bound must be between 1 and that version. Selection uses the
complete native PK/FK, including ownership components; native query filters remain active.
Ordering and the upper bound execute in SQL. Missing first/middle/tail positions, time regression,
non-UTC metadata and inconsistent stream endpoints fail before any payload is decoded. An earlier
prefix validates its creation endpoint and selected metadata, not excluded history.
An explicit version may fall inside an append batch and reconstruct intermediate state that was
never served as a committed inline aggregate. Recorded timestamps are not unique batch identities.

Results retain each event's version and recorded time. The reader tracks/saves nothing and
requires no transaction for ordinary reads. Like `InlineStateReader.ReadAsync`, it throws
InvalidOperationException before any query when the context's transaction was ended underneath EF.
Missing streams, recorded-time cutoff selection,
tenant admission and live-view evolution remain consumer policy. Rebuilding uses the same scoped
module context and its explicit transaction. A later committed append is excluded from an already
observed prefix; only a fresh stream observation discovers it.

Argument errors and unsupported native mappings propagate as native argument/operation exceptions.
Range gaps/order/time regression use EventHistoryException from Events.History. Invalid stream,
UTC or endpoint metadata uses InvalidDataException. Decoder/EF/provider faults propagate, and a
cancelled read throws [`OperationCanceledException`](#cancellation). There is no retry,
streaming/page limit, global ordering, catch-up or repair in the reader. Payload upcasting can be
supplied in the consumer's decoder through optional
[Events.Serialization](../../Gloaming.Events/Gloaming.Events.Serialization/README.md);
it adds no dependency or automatic repair to this package.
The entire selected prefix is materialized; no capacity/performance guarantee is made.

## Encoding and EF tracking

AggregateStateMapping explicitly restores a domain aggregate from its persistence record and
encodes its evolved state into a fresh detached record. EventRecordMapping encodes each concrete
event into its envelope. These mappings keep domain construction, payload codecs and consumer
ownership fields explicit. They do not create objects through inferred constructors.

The domain aggregate and tracked EF state record are separate objects. Command decisions evolve
the aggregate first. The library validates all event/state encodings before tracking anything,
then attaches the observed record to preserve its original concurrency values and copies the
encoded values into it. Missing state is added instead. No save or commit happens in this step.
JsonElement.Clone gives an envelope payload an independent JSON document lifetime; it does not
control EF tracking or make JSON mutable. One append per loaded aggregate is supported: pending
facts remain on the aggregate, so a second append through the same observation is rejected even
after SaveChanges. Discard the context and aggregate after rollback or faults.

## Payload admission

Each event payload supports at most 64 nested JSON containers, only numbers and strings
PostgreSQL JSONB can store, no object that repeats a property name, which JSONB would
collapse to its last value, and no number whose positional form is more than 320 characters
longer than written: the same rule as
[message payloads](../../Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission),
applied through [Gloaming.Json](../../Gloaming.Json/README.md#admission-rule). Its JSON text can
also be at most the events table's budget in UTF-8 bytes, counted as given, whitespace and
escapes included ([size budget](../../Gloaming.Json/README.md#size-budget)). The budget is
`EventSourcingStorageOptions.MaxPayloadBytes`, 1 MiB (1,048,576 bytes) unless set; it is
recorded on the events entity type only when set to another value, so a model that keeps the
default doesn't change:

```csharp
model.ConfigureEventSourcingStorage<StreamRow, EventRow>(
    new EventSourcingStorageOptions { MaxPayloadBytes = 4 * 1024 * 1024 }
);
```

`AppendAsync` rejects a violation, and a payload over the budget, with `JsonException` while it
encodes the batch, before anything is tracked, even when the mapping's serializer or parser
allowed more; the size message is `The event payload exceeds <n> bytes of JSON text.` The rule's
limits are fixed constants, not options. `ConfigureEventSourcingStorage` throws
`ArgumentOutOfRangeException` for a budget that is not positive.

The depth bound keeps every admitted payload readable by the
[committed feed](../Gloaming.EventSourcing/README.md#committed-event-feed-contract), whose page
byte limit must still cover the payload as the database renders it
([PostgreSQL](../Gloaming.EventSourcing.Postgres/README.md#reads-and-turns)).
It covers the payload only. Other envelope columns, stored rows read by history, rebuild or
regeneration, and rows that bypass `AppendAsync` are not checked: an event row staged directly
through EF, a payload replaced on a tracked row after the append, other sessions and native SQL.
Consumers still bound their own collection sizes and decoder limits. See
[ADR 0034](../../../docs/adr/0034-durable-json-admission.md).

## Executable examples

- Aggregate writes: [StockPositionCommands](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionCommands.cs)
  shows load/create, state-dependent decisions and append; [Inventory issue tests](../../../samples/Wholesale/Tests/EventPersistence/AppendTests.StateDependent.cs)
  supply explicit transactions, save/commit and rollback.
- Required inline aggregate: [StockPositionStateMapping](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionStateMapping.cs)
  converts domain/persistence state; [StockPositionQueries](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionQueries.cs)
  reads that stored state in one statement. This is the single required aggregate,
  not an additional persisted read projection.
- Explicit rebuild: [StockPositionRebuilder](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionRebuilder.cs)
  delegates history loading and evolution; [Inventory rebuild tests](../../../samples/Wholesale/Tests/EventPersistence/AppendTests.Rebuilding.cs)
  run it inside a caller transaction that commits or rolls back.
- Minimal consumer without tenant or codec setup: [Ledger consumer](../tests/Behaviour/EventStore/RebuildConsumer.cs)
  and [executable rebuild tests](../tests/Behaviour/EventStore/RebuildBehaviour.cs).

Run the canonical [Wholesale product](../../../samples/Wholesale/README.md) through its API and
[Worker module operations](../../../samples/Wholesale/Worker/README.md#module-operations).

## Independent maintenance

Derive AggregateRebuilder<TAggregate,TEvent,TStreamRecord,TInlineStateRecord>, which implements
the core's `IAggregateRebuilder<TAggregate>`, supplying the typed context,
stream type, state mapping and IEventHistoryReader<TEvent,TStreamRecord>. Implement Rehydrate using
effect-free historical evolution, without producing pending events or re-running eligibility.
The rebuilder requests the complete observed prefix from the reader and validates the result
with EventHistoryReader's own prefix rules, so an independently implemented reader meets the
same range, UTC and endpoint checks and fails with the same exceptions. It does not inject
IEventStore: that interface owns writing, and maintenance can be registered without command
writing. StockPositionRebuilder passes its module reader directly to the base constructor.

~~~csharp
await using var transaction = await database.Database.BeginTransactionAsync(token);
var result = await rebuilder.RebuildAsync(id, token);
await transaction.CommitAsync(token);
~~~

`RebuildAsync` saves its own repair inside the caller's transaction, and the caller commits or
rolls back. It requires the context's transaction to be open ("A rebuild requires the caller's
open transaction.") and a context that tracks no entities ("Rebuild in a context that tracks no
entities."), because its save writes everything the context tracks. It returns null for a missing
filtered stream.
It validates prefix length/order/UTC endpoints and reconstructed identity/version/no pending
facts, then inserts missing state or copies encoded values into the observed row and saves the
header and state. It can repair
an unreadable body without decoding it. The header and the state row are read in one
statement, and read again while their versions disagree until two reads observe the same rows,
so no append committed between them: state ahead of its header is corruption and
rejects repair with InvalidDataException. Healthy state need not be
rewritten. Repair preserves facts, event version and recorded times, changing only the header's
technical stamp. It is not a maintenance scheduling framework.
After a successful save the rebuild stops tracking both rows, so the same context can rebuild
another stream in the same transaction. A failed rebuild, including a lost race at its save,
leaves its rows tracked: roll back, discard the context and replay from fresh state.

Every append and repair generates a new stamp. A stale writer can decide from pre-repair state,
but its native header UPDATE loses after repair commits. An append can likewise invalidate a
rebuild that has read the stream but not yet saved; that rebuild then throws the native
DbUpdateConcurrencyException, which
[EventStreamConflicts](#classifying-a-lost-race) classifies. Two repairs compete through the same
token. This is optimistic online
maintenance: Gloaming adds no gate before the read. Operations that both load before either
saves overlap, and the loser fails at save. With `READ_COMMITTED_SNAPSHOT` off, SQL Server's
default, a load that starts after another writer saved waits for that writer's open transaction
on the stream and reads what it committed, so that later operation doesn't lose; SQL Server can
also end one of two interleaved operations as a deadlock victim (error 1205), a transient
failure for the caller's retry policy. One load
statement then reads no snapshot, so the store reads the header and state again while their
versions disagree and reports only a repeated disagreement as corruption. The suites run on SQL
Server with the option both on and off. SQLite allows one writer at a time: the `BEGIN` above
waits for an open writer and can fail with `SQLITE_BUSY` before anything loads, and the
transaction runs serializable (a read-committed request is reported as Serializable). Repair cannot undo a bad
command already committed before capture. Consumers may add operational
exclusion, retries from fresh loads or maintenance windows as their policy requires.

## Complete regeneration operations

`AggregateRegenerator<TAggregate,TContext>` is an optional executor over the provided rebuilder.
Calling it delegates one complete maintenance operation, including its native transaction,
commit and cleanup. Direct `IAggregateRebuilder<TAggregate>` calls above save in a transaction
their caller commits. Ordinary stores and reads never invoke regeneration.
The executor needs no separate package or provider dependency.

Register the native typed context and the rebuilder with `AddAggregateRebuilder<TAggregate,TRebuilder>()`.
The executor can be constructed directly or registered using native DI; its only constructor
dependency is `IServiceScopeFactory`. Each attempt creates a new scope, resolves the selected
`TContext` and rebuilder, begins a native transaction that requests read committed (SQLite runs
it serializable and reports so), rebuilds and commits. The
rebuilder must use that scope's `TContext`; the executor commits only that context's transaction.

```csharp
var executor = new AggregateRegenerator<Ledger, LedgerDatabase>(scopes);
var result = await executor.RegenerateAsync(
    id,
    new AggregateRegenerationOptions
    {
        MaxAttempts = 3,
        RetryDelay = TimeSpan.FromMilliseconds(100),
    },
    token);
```

The [independent direct-JSON ledger proofs](../tests/Behaviour/EventStore/RegenerationBehaviour.cs)
exercise this public executor without Wholesale, tenancy or serialization packages. The
[stock-position adoption](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionMaintenance.cs)
supplies a consumer-owned native scope-factory decorator that publishes its already-authorized
immutable tenant before returning each scope. Initialize required context before resolving the
attempt's DbContext; complete asynchronous admission before invoking the executor. A factory
must dispose a created scope if initialization fails before returning it. Inventory resolves
only synchronous context-establishment services before that return. An initialization failure is
thrown and not retried. Consumers needing no operation context use the ordinary native scope
factory. Context establishment grants no authority.

Options default to one attempt and zero delay. MaxAttempts must be positive; RetryDelay is a
constant nonnegative interval within native Task.Delay's supported range. Invalid arguments
throw before an attempt. Ambient transactions and nonfresh contexts are rejected; there is no
adoption of another operation's transaction. A context is fresh when it tracks nothing, has no
transaction and its connection is closed, so a scope factory must not open the connection first.

| Result status | Meaning |
| --- | --- |
| Completed | Commit acknowledged. CapturedHead identifies the repaired head at that commit. |
| NotFound | No stream within the consumer's native filter; nothing was written. |
| Conflict | Recognized contention exhausted the selected attempt budget; nothing was written. |

Every other ending is thrown, after the attempt's transaction and scope are disposed:

| Exception | Meaning |
| --- | --- |
| `OperationCanceledException` | Cancellation before entering commit, also before the first attempt, during a retry delay, or before a rebuild that would end NotFound or Conflict has ended; work/context discarded. |
| `CommitNotConfirmedException` | Commit was attempted but acknowledgment failed; `StreamId` is the stream and InnerException is what the commit threw. The repair may be durable, and there is no automatic retry. |
| Any other | The original pre-commit failure, including integrity, scope creation or SQL errors. |

Cancellation requested once commit has begun is not observed: the commit runs to its outcome. The
driver's own timeout bounds it, on PostgreSQL the connection string's `Command Timeout`, and the
operation then throws `CommitNotConfirmedException`.
Earlier cancellation throws `OperationCanceledException` on every database. SqlClient can report a
cancelled statement as a failure, such as `DbUpdateException`; that failure is then the inner
exception. The operation recognizes it by the `DbException` in its chain, so with the token
cancelled a real database error is reported as a cancellation too. Outside the rebuild's own reads
and save, an `InvalidOperationException` without one is thrown as it is, also when it is SqlClient's
rare report of a cancelled command.

The result carries Attempts, CapturedHead once Completed, and CleanupFailure. The executor attempts
both transaction and scope disposal, and failed cleanup prevents automatic retry. After an
acknowledged commit, CleanupFailure holds what cleanup threw and the status stays Completed;
inspect it if cleanup diagnostics matter. A cleanup failure never replaces the operation's own
failure, and it is thrown when nothing was committed. The executor does not log exception
messages; the consumer chooses safe presentation and exit codes.

The executor reports no intermediate progress. A host that wants a log line prints it from the
result or the exception, as the Wholesale CLI does.

A failed save of the rebuild permits retry only when
[EventStreamConflicts](#classifying-a-lost-race) classifies it as a lost race and every entry it
names belongs to that attempt's context; replay reads header and state as loading for writing
does, again while their versions disagree until the observation repeats, so it raises no
conflict of its own. An InvalidDataException, such as state ahead of its header, a
concurrency entry from another context, a serialization failure or deadlock, or an unrelated
SQL constraint is not contention. Two
repairs inserting the same missing state lose with a unique violation on the state row, which
is contention too where the classifier recognizes it: on SQL Server, set
`AggregateRegenerationOptions.UniqueViolations` to the database's rule (see
[classifying a lost race](#classifying-a-lost-race)), or that attempt fails without a retry. A
classifier that throws recognizes no lost race: the save's own failure is thrown, not the
classifier's, and there is no retry. When an attempt's rebuild fails, including a lost race,
CapturedHead is null.
Dispose/restart explicitly after correcting an error or inspecting an indeterminate outcome.

Replay must be deterministic and free of external effects. Explicit restart replays the full
current prefix and may change the technical stamp again. Full history remains materialized in
memory; synchronous consumer evolution is uninterrupted. Cancellation is checked at IO/stage
boundaries, with no large-stream performance or mid-evolution latency guarantee. Continuous
writes can exhaust retries. Admission, retry values, logs, reducer rollout, any pause/drain
window and scheduling remain consumer-owned. Bad retained facts and previously committed bad
business decisions are not repaired by regenerating derived state.

The [operator guide](../../../samples/Wholesale/Worker/Maintenance/stock-regeneration.md) demonstrates finite regeneration with explicit admission and execution options.

## Registration, errors and recovery

AddEventStore<TAggregate,TStore>() registers writing only. AddAggregateRebuilder<TAggregate,
TRebuilder>() registers maintenance only; call both to register both roles. Each role is
scoped and aliases its concrete implementation through ordinary DI. An existing registration of
the implementation is kept; a second call for one aggregate, or a call where its interface is
already registered, throws InvalidOperationException. Native overrides after the call remain
possible.
The writing helper supplies TimeProvider.System if absent. Separate role constructors choose
explicit typed contexts, so a common scope never resolves an ambiguous bare DbContext. Writing
requires no history registration; maintenance requires no writer registration.

Malformed caller input uses native argument errors. Unsupported models, missing, ended or replaced
transactions, invalid observations, empty or repeated append, a row from your event mapping that
the store refuses, no header from `CreateStream` or one without its complete key, no row from your
state mapping and a clock before 1970 use InvalidOperationException; a store refuses an unsupported
model when it is constructed. A load that returns no aggregate and a history reader that returns
no list or a null event use InvalidDataException. So do invalid persisted state and history
metadata, including inline state ahead of its header in a repeated observation of the store or
rebuilder. History range gaps/order, missing or extra trailing positions and
time regression use EventHistoryException. A stream that is not at the caller's expected version
uses `StreamVersionMismatchException` from `Gloaming.EventSourcing`, with `StreamId`, `Expected`
and `Actual` (null for a missing stream): `GetForWritingAsync` with an `expectedVersion` the
stream doesn't have, `AppendAsync` of an aggregate that expects an existing version for a stream
loaded as missing, and `InlineStateReader.ReadAsync` when the state is ahead of a header the caller
read separately. It is not a `DbUpdateException`, so `IsStreamConflict` never sees it and an EF
retry on `DbUpdateConcurrencyException` doesn't retry a stale command; reload only when your
expectation came from an earlier read rather than from the client.
An inadmissible or over-budget payload uses `JsonException` (see
[payload admission](#payload-admission)), and a non-positive
`EventSourcingStorageOptions.MaxPayloadBytes` makes `ConfigureEventSourcingStorage` throw
`ArgumentOutOfRangeException`.
SQL conflicts use native EF/provider errors, including possible per-stream position/creation
constraint failures before the header UPDATE. Codec errors and overflow propagate.
Equal UTC recorded times are allowed.

### Cancellation

A load, a history or inline state read and a rebuild throw `OperationCanceledException` with the
caller's token on every database when the token is cancelled before they complete. EF on SQL Server can
report the cancelled statement as `SqlException`, `DbUpdateException` or `InvalidOperationException`;
that exception is then the inner one. With the token cancelled, a database error that has another
cause is reported in the same way, and so is a refusal by a save guard or an interceptor that a rebuild's
save runs. SQLite doesn't interrupt a wait for a lock: there the call ends only when the lock is released
or the command timeout passes.

What you run yourself reports as EF does. That includes the save after `AppendAsync`, which itself runs
no SQL, and the queries of your own `LoadAggregateAsync`.

### Classifying a lost race

`EventStreamConflicts.IsStreamConflict(failure)` tells a retryable lost race from other save
failures, without EF-generated constraint names. It returns true for
a `DbUpdateConcurrencyException`, or a `DbUpdateException` whose inner `DbException.SqlState`
is `23505` (unique violation), when every entry the failure names is a stream header, an event
envelope or an inline-state row. That covers a stale header token, a lost event position and a
lost stream creation. After true, dispose the context and aggregate, reload and decide again.
Only Npgsql reports `SqlState`. On another database pass its unique-violation rule as an
`IUniqueViolationClassifier`: `IsStreamConflict(failure, classifier)` applies every other rule
unchanged.
A serialization failure (`40001`) or deadlock (`40P01`) is not a stream conflict. Npgsql 11
reports both as a `DbUpdateConcurrencyException`; the classifier still returns false for them,
whatever exception type the provider uses and wherever the state sits in the inner exception
chain (a wrapping `DbException` without a `SqlState` doesn't hide it), so its answer doesn't
depend on the provider version.
The optional executor throws it after that attempt instead of retrying. Retrying a
database-level transient failure is the caller's policy: check the inner `DbException.SqlState`
in your own `catch`. A deadlock does not always arrive as a `DbUpdateException`; see
[what each database throws](#several-streams-in-one-transaction).

```csharp
catch (DbUpdateException failure) when (EventStreamConflicts.IsStreamConflict(failure))
{
    // Another writer won this stream: retry the command from a fresh context.
}

// On SQL Server, with a reference to Microsoft.Data.SqlClient:
sealed class SqlServerUniqueViolations : IUniqueViolationClassifier
{
    public bool IsUniqueViolation(DbException exception) =>
        exception is SqlException { Number: 2627 or 2601 };
}
```

The classifier needs no registration and reads nothing. A failure that names any other row,
such as a unique violation in a table the same save writes (for SQL Server see below), returns
false. Npgsql can report every row of the failed command batch, so a lost race in a save that
also writes other rows returns false as well (observed for both a lost creation and a lost event
position; on SQL Server, for a lost creation). Any unique violation among stream rows counts,
including a duplicate event id, which only a writer that bypasses the store can cause.
SqlClient leaves `SqlState` null, so on SQL Server the single-argument overload doesn't recognize
a lost insert (error 2627 or 2601); pass the classifier above, and set it as
`AggregateRegenerationOptions.UniqueViolations` so `AggregateRegenerator` retries a lost insert
of missing inline state. SQLite's single writer prevents the race. A lost concurrency-token
update is a conflict whatever the provider.

On SQL Server a unique violation in your own table can also return true with the classifier, when
the same `SaveChanges` appends events. SqlClient names the violated constraint only in the message
text, and in a batched save EF can name an event envelope although your row failed. Save your own
rows first and the append in a second `SaveChanges`, in one transaction: your duplicate then
returns false, and a lost creation or event position returns true. If your rows reference a stream
that the same transaction creates, save the append first and your rows second; the answers are the
same. The second save adds a cost that doesn't grow with the number of events, unlike
`MaxBatchSize(1)`, which also makes EF name the right row.

Dispose the whole transaction/context and aggregate after faults or rollback; reload and decide
again. Direct store/rebuilder calls have no automatic retry or completion; the optional executor
above supplies bounded maintenance execution only. Complete key/tenant admission remains
consumer-owned. PostgreSQL tests exercise actual native SQL, rollback and fresh recovery.

## Committed feed projection runner

`ProjectionRunner<TContext>` runs one
[committed feed](../Gloaming.EventSourcing/README.md#committed-event-feed-contract) turn or
activation for a reducer that writes through EF, over any database package's `EventFeed`:

```csharp
// The factory establishes required operation context before resolving ReportingDatabase.
var runner = new ProjectionRunner<ReportingDatabase>(scopeFactory, new PostgresEventFeed(location));
var generation = new ProjectionGeneration("balances", "2026-v2", "balances-reader-v2");
var turn = await runner.ProjectNextAsync(generation, new BalancesProjection(decoder), limits, token);

sealed class BalancesProjection(BalanceDecoder decoder) : IProjection<ReportingDatabase>
{
    public async Task ApplyAsync(ReportingDatabase db, string selectedGeneration,
        FeedPage facts, CancellationToken cancellation)
    {
        // Decode consumer-owned aliases/schema/body, select complete ownership keys,
        // and write only rows qualified by selectedGeneration; the turn saves staged rows.
        await decoder.ApplyBalancesAsync(db, selectedGeneration, facts.Events, cancellation);
    }
}
```

Every operation owns a fresh scope and context and begins a ReadCommitted transaction through it.
Ambient transactions, already open connections and pretracked, enlisted or current-transaction
contexts throw `InvalidOperationException`, with
`Feed operations own their database transactions; ambient transactions are unsupported.` or
`Feed operations require a fresh context.`; factories must return a
context whose connection is closed. The reducer writes
generation-qualified output in the turn's transaction: it can stage EF changes, save them itself
or run SQL on the context's connection. The runner then saves what is still staged, the feed
advances the checkpoint, and the runner commits both together, only for `Applied` or `Activated`.
It may run the reducer again after a rollback.

A reducer that replaces the transaction, commits, rolls back or disposes it through EF or
natively, or closes the connection fails the turn with
`The callback replaced or completed the owning transaction.`; the runner checks this once, after
the reducer and before its save. A driver that reuses a native
transaction object for the next transaction begun natively on the connection, as Npgsql does, lets
a reducer that ends the transaction and natively begins another pass that check; the PostgreSQL
feed then [fails the turn](../Gloaming.EventSourcing.Postgres/README.md#reads-and-turns)
after the save, and the runner rolls both back. If the reducer disposed the transaction and closed
its connection, and another connection then began one on the same pooled session, that check can
pass too; the turn then fails in the save or in the feed, and stores nothing. The runner cannot undo
what the reducer committed itself, or other effects of unsupported reducer behaviour.

The runner trusts the context's save, as the event store does, and reads no output back. After its
save it checks only the change tracker: a staged insert or update left pending, as when an
interceptor suppresses the save, or detached, and a staged deletion left pending, fail the turn
with `The projection save left staged writes unsaved or detached.` before the checkpoint
advances. The runner runs no change detection of its own and saves under the context's own
setting: with automatic detection off, the reducer calls `ChangeTracker.DetectChanges()` itself,
as native EF requires; an edit it leaves undetected is not written, and the checkpoint still
advances. A save interceptor that accepts changes without writing them, detaches a deletion or
rolls a savepoint back, and a trigger that rewrites an output row, are the consumer's own code and
schema; the runner does not detect them, and it does not check output the reducer writes with SQL.
A save interceptor that ends the owning transaction fails the turn with the feed's or the driver's
exception. When it commits after the save, or ends the transaction through EF before the save, the
output is stored without its checkpoint, and the next turn applies the same events again.
Any entity type EF can save can be an output. A page can hold events of several owners, so the
projection's credentials must be able to write every row a page produces. Reducers bound their
own fan-out; page limits do not bound how many output rows a reducer stages.

Poison input, native constraint, checkpoint or save failures and other exceptions are thrown as they
occurred, once the transaction and scope are disposed, and so is cancellation before commit,
including cancellation requested before a turn or activation that commits nothing has ended. A
database error after the caller cancelled is reported as the cancellation, as in a
[regeneration](#complete-regeneration-operations). Once
commit starts, cancellation no longer applies, and a missing acknowledgment throws
`CommitNotConfirmedException`, whose `ProjectionName` and `Generation` name what was being
committed and whose InnerException is what the commit threw. Inspect retained state before
deciding whether to resume
([PostgreSQL](../Gloaming.EventSourcing.Postgres/README.md#inspect-state-after-an-indeterminate-commit),
[SQLite](../Gloaming.EventSourcing.Sqlite/README.md#inspect-state-after-an-indeterminate-commit)).
Never automatically repeat external work. If cleanup fails after an acknowledged commit, the
result keeps its status and `CleanupFailure` holds the error; a cleanup failure never replaces the
operation's own failure, and it is thrown when nothing was committed. The feed's own SQL runs on
the context's connection under that connection's default timeout; the runner's save takes EF's
command timeout. On PostgreSQL the default is the connection string's `Command Timeout`, not EF's.
On SQLite, EF's `CommandTimeout` option
[sets the default](../Gloaming.EventSourcing.Sqlite/README.md#the-sqlite-contract) of a
connection that EF creates or that you pass to `UseSqlite`, so the feed's SQL takes it there too;
a connection set with `SetDbConnection` keeps its own. Hosts own polling, supervision and retry
presentation.

## Not supported

- A global feed, projection engine or projection worker. The separately selected
  [committed feed](../Gloaming.EventSourcing/README.md#committed-event-feed-contract) packages
  supply committed multi-stream reads; the [runner](#committed-feed-projection-runner) runs one
  turn when called.
- Additional inline views beyond the one required aggregate; consumers compose their own.
- Snapshot or delta catch-up. Required inline state matches the exact head; full replay is the
  explicit maintenance above.
- Stream deletion or branching, automatic history retention and import/export.
- Pessimistic or provider-specific locking; maintenance is optimistic.
- Tracker rollback, concurrent context use, automatic ambiguous-commit reconciliation and
  fencing of uncooperative writers.
- A scheduler, hosted service, durable job queue, multi-target progress or scaling for
  regeneration.
- Built-in messaging, audit or cross-module composition; the caller composes them in its own
  transaction.

See the [aggregate core](../Gloaming.EventSourcing/README.md),
[test-owned counter mapping](../tests/Fixtures/CounterStorage/README.md) and
[tenant-owned composition](../../../samples/Wholesale/Worker/Maintenance/BusinessOperations.cs).
