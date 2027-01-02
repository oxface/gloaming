# Gloaming.EventSourcing.EntityFrameworkCore

Stores an aggregate as its events in your EF Core context, with its current state in one row beside them, saved and
committed together in your transaction.

## When to use it

- The history of one aggregate is business data: what happened, in order, never changed.
- Two commands that decide on the same stream must not both win.

Ordinary EF state is simpler for everything else. Your aggregate implements the contracts of
[Gloaming.EventSourcing](../Gloaming.EventSourcing/README.md).

## Install

```bash
dotnet add package Gloaming.EventSourcing.EntityFrameworkCore
```

It brings EF Core Relational, `Gloaming.EventSourcing`, `Gloaming.Events.History`, `Gloaming.Json` and
`Gloaming.EntityFrameworkCore`, and no database provider. It is tested on PostgreSQL, SQL Server and SQLite
([limits of each](../../../docs/compatibility.md#database-support)).

## Example

```csharp
public sealed class LedgerStore(LedgerDatabase database, TimeProvider clock)
    : InlineStateEventStore<Ledger, Movement, LedgerStream, StoredEventRecord, BalanceRow>(
        database, new LedgerEventMapping(), new LedgerStateMapping(), clock)
{
    protected override LedgerStream CreateStream(Guid id) => new();
}

// In the registration:
services.AddEventStore<Ledger, LedgerStore>();

// In the operation, with the injected LedgerDatabase and IEventStore<Ledger>:
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var ledger = await store.GetForWritingAsync(id, expectedVersion, cancellationToken) ?? Ledger.Create(id);
ledger.Move(5);
await store.AppendAsync(ledger, cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

## Guides

- [Load, decide and append](#load-decide-and-append), [lost races](#classifying-a-lost-race),
  [history](#bounded-event-history) and [changing the state](#changing-the-inline-state-or-evolve).
- [Repair a state row or run a projection](../docs/maintenance.md): `AggregateRegenerator`, `ProjectionRunner`.

## Map the rows

```csharp
modelBuilder.ConfigureEventSourcingStorage<LedgerStream, StoredEventRecord>(new() { Schema = "ledger" });
modelBuilder.Entity<StoredEventRecord>().Property(row => row.Payload).HasColumnType("jsonb"); // PostgreSQL

var balance = modelBuilder.Entity<BalanceRow>();
balance.HasKey(row => row.LedgerId);
balance.HasOne<LedgerStream>().WithMany().HasForeignKey(row => row.LedgerId);
balance.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
balance.Property(row => row.State).HasColumnType("jsonb");
```

- **The header** implements `IEventStreamRecord` and can have columns of your own, which `CreateStream` fills.
- **The event row** is `StoredEventRecord` or your own `IStoredEventRecord`. Your `EventRecordMapping` gives each
  event a name, a schema version and a payload. The library sets its ID, stream, version and time.
  [Gloaming.Events.Serialization](../../Gloaming.Events/Gloaming.Events.Serialization/README.md) can encode it, but
  isn't required. SQL Server and SQLite need a [value converter](../../../docs/compatibility.md#database-support) for
  the `JsonElement`.
- **The inline state row** implements `IInlineStateRecord`, one for each stream. Its primary key is its foreign key to
  the header's whole primary key. Map a value object in it as a complex type: an owned type is refused. The row can
  have navigations for your queries, but `ToRow` leaves them empty and sets the foreign key property.
- **Triggers on SQL Server.** Declare an enabled `UPDATE` trigger on the streams table or a state table in your EF
  model. On any of the three tables, declare an enabled `INSERT` trigger if EF reads back a value the database
  generates on insert. For these writes EF uses `OUTPUT` without `INTO` by default, which SQL Server refuses with
  error 334 when a trigger is enabled for that action.
  After the mapping above, add `modelBuilder.Entity<LedgerStream>().ToTable(table => table.HasTrigger("audit_streams"));`
  for the header, or `balance.ToTable(table => table.HasTrigger("audit_balances"));` for the state row.
- **Keys with an owner,** such as a tenant: an overload takes the key expressions. Keys are mapped properties without
  a value converter, and each row type is an ordinary entity in one table.
  The store, the rebuilder and the regenerator find a stream by its ID alone, so the header needs a query filter on
  the owner. The [ownership filter](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore/README.md) of
  `Gloaming.Tenancy.EntityFrameworkCore` is one; declare it on the event and state rows too, for your own queries.
- **One configuration for each event row type.** A later call for the same one must give the same header row type,
  options and keys, or it throws `InvalidOperationException` while the model is built. Two event row types can share a
  header row type; their calls must give the same streams table, schema and header key.

The library keeps the three kinds of rows consistent for its own writes, when every store of a stream family has the
same inline state: a store without it appends and leaves the state behind. It doesn't stop EF, SQL or a bulk update
from changing the rows directly.

### Do not hide a stream from its store

A query filter on the header also applies to the store. A stream that the filter hides, such as an archived one, loads
as missing. Creating it then violates the header's key, `IsStreamConflict` returns true, and "reload and decide again"
[repeats without end](../tests/EventSourcingPostgres.Tests/HiddenStreamTests.cs). Filter archived streams in your read
queries instead, and let the aggregate refuse the command. An inline state store gives the aggregate only its state
row, so record the archiving as an event. A raw store can also pass a header column to the aggregate in
`LoadAggregateAsync`.

## Load, decide and append

| Base class | How it loads |
| --- | --- |
| `InlineStateEventStore<TAggregate, TEvent, TStreamRecord, TStoredEventRecord, TInlineStateRecord>` | From the state row, which every append writes. Your `AggregateStateMapping` converts it. |
| `EventStore<TAggregate, TEvent, TStreamRecord, TStoredEventRecord>`, a raw store | From the events, in your own `LoadAggregateAsync`, for example with the [history reader](#bounded-event-history). It has no state row. |

1. **Begin the transaction** through EF, or give the context one that you began on its own connection with
   `Database.UseTransactionAsync`; commit it
   [where you began it](../tests/EventSourcingSqlite.Tests/AdoptedTransactionTests.cs). Without an open one, loading
   and appending throw `InvalidOperationException`.
2. **`GetForWritingAsync`** returns null for a missing stream. An `expectedVersion` that an existing stream doesn't
   have throws `StreamVersionMismatchException`. A state row that is missing, that has another version than its header
   or that has another recorded time throws `InvalidDataException`: nothing is replayed or repaired here.
3. **`AppendAsync`** encodes every event and the state, then tracks the new header, events and state. It runs no SQL.
   Append only when the aggregate has events, and once for each load, also after the save. When the stream was loaded
   as missing although you or the aggregate expected an existing version, it throws `StreamVersionMismatchException`.
4. **You save and commit.** The rows are saved by an ordinary EF save. After any failure or rollback, dispose the
   transaction, the context and the aggregate, load again and decide again. The store retries nothing. A message that
   you enqueue in the same transaction, such as
   [with EF on PostgreSQL](../../Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#with-ef), is sent only if
   this commits.

### Append time

Each append takes one UTC time from the store's `TimeProvider` and records it on the events, the header's `UpdatedAt`
and the inline state. When that time is before the header's `UpdatedAt`, the append records `UpdatedAt` instead, so
recorded times never go back within a stream, even when the clocks of two writers differ. Event IDs are version 7
GUIDs with that time. They are not an order, because one append shares a millisecond and clocks differ: order the
events of a stream by `StreamVersion`. A new stream with a clock before 1970 throws `InvalidOperationException` before
anything is tracked.

### Deciding from a stream you only read

This holds at read committed, the only isolation level that its tests run at, on PostgreSQL and SQL Server. An append
checks the streams that it writes. A stream that the transaction only loaded can change before the commit, and the
append [still commits](../tests/Behaviour/EventStore/CompetingWriterBehaviour.cs). When a decision depends on such a
stream, update its header before you save the append, because with the PostgreSQL feed the statement
[can deadlock](../tests/EventSourcingPostgres.Tests/PostgresDeadlockTests.cs) with that stream's writer after
the save:

```csharp
Guid stamp = Guid.NewGuid();
int unchanged = await database.Set<LedgerStream>()
    .Where(row => row.Id == read.Id && row.Version == read.Version) // the complete stream key
    .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConcurrencyStamp, stamp), cancellationToken);
```

Zero rows: the stream changed, so roll back and decide again. One row: its other writers wait for your commit and then
lose as a stream conflict. Two transactions that check each other's streams can deadlock, and only one commits.

### Several streams in one transaction

Append every stream first and call `SaveChangesAsync` once. EF then updates the streams' rows in
[one order](../tests/Behaviour/EventStore/CompetingWriterBehaviour.cs), however you appended them. Several saves in
one transaction lock the streams in your order, and two transactions with opposite orders deadlock. With the
[PostgreSQL feed](../Gloaming.EventSourcing.Postgres/README.md#installation-and-write-cost) a fixed order does not
help: the first save holds the feed's head until commit, so a second save can deadlock with a writer of just one of
the streams.

A deadlock is not a stream conflict: `IsStreamConflict` returns false. Roll back and retry the whole command. Without
a retrying strategy, the victim throws, from the outermost exception to the innermost:

| Deadlock victim | Exceptions |
| --- | --- |
| A save on [PostgreSQL](../tests/EventSourcingPostgres.Tests/PostgresDeadlockTests.cs) | `DbUpdateException`, `PostgresException` `40P01` |
| The header statement above on PostgreSQL | `PostgresException` `40P01` |
| A save on [SQL Server](../tests/EventSourcingSqlServer.IntegrationTests/SqlServerDeadlockTests.cs) | `InvalidOperationException`, `DbUpdateException`, `SqlException` 1205 |
| The header statement above on SQL Server | `InvalidOperationException`, `SqlException` 1205 |

On SQL Server, `EnableRetryOnFailure` removes the `InvalidOperationException` inside the strategy's delegate. Look for
the database's exception anywhere in the chain: a handler for `DbUpdateException` alone misses some of them.

### Classifying a lost race

`EventStreamConflicts.IsStreamConflict(failure)` tells a lost race for a stream from other failed saves:

```csharp
catch (DbUpdateException failure) when (EventStreamConflicts.IsStreamConflict(failure))
{
    // Another writer won this stream: load and decide again in a fresh context.
}
```

On SQL Server, pass the classifier of
[Gloaming.EventSourcing.EntityFrameworkCore.SqlServer](../Gloaming.EventSourcing.EntityFrameworkCore.SqlServer/README.md):

```csharp
catch (DbUpdateException failure)
    when (EventStreamConflicts.IsStreamConflict(failure, new SqlServerUniqueViolations()))
{
    // The same: load and decide again in a fresh context.
}
```

It returns true for a `DbUpdateConcurrencyException` or a unique violation when every entry that the failure names is
a header, an event or an inline state row, except when it can tell that the violated index is one of your own. That
covers a stale header, a lost event position and a lost creation.

- **SQL Server needs the classifier.** The single-argument overload recognizes a unique violation by `SqlState`
  `23505`, which only Npgsql reports. Without the classifier a lost insert returns false on SQL Server. On SQLite the
  single writer prevents that race.
- **A serialization failure or a deadlock returns false.** Npgsql 11 reports both as `DbUpdateConcurrencyException`,
  with `SqlState` `40001` or `40P01` in the chain.
  [`DatabaseFailures.IsSerializationFailureOrDeadlock`](../../Gloaming.EntityFrameworkCore/README.md#serialization-failures-and-deadlocks-on-postgresql)
  recognizes both on PostgreSQL. Whether to retry those is your decision.
- **A failure that also names another row returns false.** Npgsql can report every row of the failed batch, so a lost
  race in a save that also writes rows of your own can return false too; so can a lost creation on SQL Server.
- **SQL Server can take your own duplicate for a lost race.** When one save appends events and violates a unique
  constraint of your table, EF can name an event row, and with the classifier the answer is true. Save your own rows
  first and the append in a second `SaveChangesAsync`, in one transaction. If your rows reference a stream that the
  same transaction creates, save the append first and your rows second.
- **A unique index of your own on the header, event or state table is not a lost race.** On PostgreSQL the answer is
  false when the index is in your EF model, so declare it with `HasIndex`. On SQL Server it is false for an append and
  true for a new stream, because the driver doesn't name the index. Read the rule in the decision as well, such as
  "does this owner have another active stream?", so that the next attempt refuses. Always limit the attempts.
- **A name that isn't in your model counts as a lost race.** PostgreSQL cuts a name to 63 bytes, and for a partitioned
  table it reports the index of the partition. Give your index a shorter name.

### Retrying execution strategies

With `EnableRetryOnFailure` on the context, EF refuses a query or save in a transaction that was not begun inside its
execution strategy, so `GetForWritingAsync` throws `InvalidOperationException`. Begin, load, decide, append, save and
commit inside `Database.CreateExecutionStrategy().ExecuteAsync(...)`, with a fresh context and aggregate for each
repeat. A regeneration and a projection turn [do this themselves](../docs/maintenance.md#retrying-execution-strategies).

A read of the [history reader](#bounded-event-history), of the whole stream or a part, needs no wrapper outside a
transaction: it is one query, which the strategy repeats. In a transaction the same holds for it as for
`GetForWritingAsync`. An empty part runs no query, so the strategy has nothing to repeat or refuse there.

**The strategy can repeat a commit that took effect but was not acknowledged,** and so decide twice. To prevent that,
pass `expectedVersion`, 0 for a stream that must not exist yet, from outside the delegate: one read inside is read
again. The repeat then throws `StreamVersionMismatchException`, which can mean that your own first commit succeeded.

## Reading current state

To show current state, query the state row alone, as
[StockPositionQueries](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionQueries.cs)
does: it is one statement, and the row carries its own version and recorded time. A query that reads the header first
and then calls `InlineStateReader.ReadAsync` throws `StreamVersionMismatchException` when an append
[commits between the two](../tests/Behaviour/EventStore/StoreBehaviour.cs). The row alone does not show that it is
behind its header, or that a stream has none; a load for writing
[refuses both](../../../samples/Wholesale/Tests/EventPersistence/StockStateRowTests.cs).

## Changing the inline state or Evolve

A state row records its version and time, not the code that wrote it. After you change what the state means or how
`Evolve` computes it, a row written by the older code still matches its header and is
[accepted](../tests/EventSourcingSqlite.Tests/StateDefinitionTests.cs): a row you have not regenerated, and one that
an older node overwrites during a rolling deployment.

Keep a definition number inside the state body. Write it in `ToRow`, throw in `ToAggregate` for any other number, and
raise it with every such change. It protects only readers that check it, so put it in the first version of a state,
and check it as well in a query that [reads the row alone](#reading-current-state). Do not give it a column of its
own: an older writer replaces the whole body, but leaves a column it does not map as it was.

A refused stream stays refused until it is [regenerated](../docs/maintenance.md#regenerate-one-stream), which does not
read the old body. Older nodes that check the number refuse the regenerated rows, so stop them first or accept those
failures.

## Bounded event history

Derive `EventHistoryReader<TEvent, TStreamRecord, TStoredEventRecord>`, pass the context and stream type to its
constructor and implement `DecodeEvent`. A raw store and a [rebuild](../docs/maintenance.md#rebuild-one-stream) read
through it:

```csharp
var events = await history.ReadAsync(observedStream, cancellationToken: cancellationToken);
```

You read the header first. `ReadAsync` returns every event from version 1 to the header's version, or to an earlier
`throughVersion`, and leaves out what was appended later. It checks positions and times before it decodes a payload:
`EventHistoryException` for a gap, a missing or extra version or a time that goes back, `InvalidDataException` for a
header or times that don't fit. A version inside an append is a state that no reader ever saw committed. All selected
events are in memory, so show a long stream [in parts](#a-part-of-a-stream).

It needs no transaction, tracks nothing and keeps your query filters. Like `InlineStateReader.ReadAsync`, it throws
`InvalidOperationException` before any query when the context's transaction was ended underneath EF.

### A part of a stream

`ReadBeforeAsync` returns the last events before a version, and `ReadAfterAsync` the first ones after a version:

```csharp
// The newest events, then the ones before them. An existing stream has at least one event.
var latest = await history.ReadBeforeAsync(stream, maxCount: 50, cancellationToken: cancellationToken);
if (latest[0].StreamVersion > 1)
{
    var earlier = await history.ReadBeforeAsync(stream, latest[0].StreamVersion, 50, cancellationToken);
}

// Later: read the header again, then only what was appended since.
var current = await database.Set<LedgerStream>().AsNoTracking()
    .SingleAsync(row => row.Id == stream.Id, cancellationToken);
var added = await history.ReadAfterAsync(current, latest[^1].StreamVersion, 50, cancellationToken);
```

| | `ReadBeforeAsync` | `ReadAfterAsync` |
| --- | --- | --- |
| Version | 1 to the header's + 1, excluded; null starts at the end | 0 to the header's, excluded; 0 starts at the first event |
| There is more when | The first returned version is above 1 | The last returned version is below the header's |
| Empty when | `beforeVersion` is 1 | `afterVersion` is the header's version |

- **Order and limit.** Both return the events in ascending order, at most `maxCount`, which is from 1 to 1,000 and 100
  unless given. Each call is one query for at most `maxCount` + 1 rows, or none for an empty part.
- **A version from a client** can be out of range, which throws `ArgumentOutOfRangeException`. Compare it with the
  header's version first. A version past the header's means that the header is older than what the client has seen.
- **An append between two reads** is left out until you read the header again. The parts have no overlap and no gap,
  also with a newer header.
- **What is checked.** The header, and of the part's events everything that `ReadAsync` checks. The event before the
  part is read too, to check its version and time, but not decoded: when it is missing or damaged, the part fails.
- **What is not checked.** Events further away: a part can succeed although another part of the stream is damaged. The
  times of the first and last event are compared with the header only when the read reaches them. So use a part to show
  history, and never to rebuild state.

The rest is as for `ReadAsync`. Your own `IEventHistoryReader` has both methods through default bodies, which call its
`ReadAsync` from version 1 to the end of the part. Implement them when its streams are long. For an empty part they
call nothing: they check the header's version and times, but refuse neither a header of another stream type nor a
transaction that has ended.

## Payload admission

`AppendAsync` refuses a payload with `JsonException`, before anything is tracked, when it breaks the
[admission rule](../../Gloaming.Json/README.md#admission-rule), such as more than 64 nested containers or a repeated
property name, or when its JSON text is over the events table's
[size budget](../../Gloaming.Json/README.md#size-budget). The budget is `EventSourcingStorageOptions.MaxPayloadBytes`,
1 MiB unless set. Another value is recorded in the model and so in your migration snapshot; one that is not positive
throws `ArgumentOutOfRangeException` when the model is built.

Only the payloads that `AppendAsync` writes are checked, not the other columns, the stored rows that a reader or
rebuild reads, or what you write around the store. PostgreSQL
[can return a value longer](../../Gloaming.Json/README.md#a-value-can-read-back-longer) than it was written, which
matters for the [page limit of a feed](../Gloaming.EventSourcing.Postgres/README.md#choose-the-byte-limit).

## Registration and errors

`AddEventStore<TAggregate, TStore>()` and `AddAggregateRebuilder<TAggregate, TRebuilder>()` register one role each,
scoped, and neither needs the other. The first also registers `TimeProvider.System` when no `TimeProvider` is
registered. A second registration of the same role for one aggregate throws `InvalidOperationException`.

| Exception | When |
| --- | --- |
| `InvalidOperationException` | The transaction is missing, ended or was replaced; the model isn't mapped as required, thrown by the store's constructor; an append is empty or repeated; `CreateStream` or a mapping returned something that the store refuses. |
| `StreamVersionMismatchException` | The stream isn't at the version that you expect. `ObservedVersion` is null for a missing stream. It is not a `DbUpdateException`, so a retry on lost races doesn't repeat a stale command. |
| `CommitNotConfirmedException` | `AggregateRegenerator` and `ProjectionRunner` commit their own transaction, and this commit was not acknowledged. **The write can be stored,** so read what is stored before you go on ([regeneration](../docs/maintenance.md#regenerate-one-stream), [projection](../docs/maintenance.md#how-a-turn-ends)). |
| `InvalidDataException`, `EventHistoryException` | Stored rows are damaged or don't fit each other, or a load returned no aggregate or one at another version. |

A refused payload throws [`JsonException`](#payload-admission). What your own `Evolve`, mappings and decoder throw
passes unchanged.

### Cancellation

When you cancel a load, a history or inline state read or a rebuild and it then fails in EF or the
driver, it throws `OperationCanceledException` with your token, on every database. The cancellation
can hide another failure, and SQLite doesn't interrupt a wait for a lock: see
[the caller's cancellation](../../Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors).

The same happens when your own `LoadAggregateAsync` or `IEventHistoryReader` ends, after you
cancelled, with a cancellation of another token or with an exception that has a `DbException` in its
chain. That exception is the inner one. Any other failure of theirs is thrown as it is, and a call
that completes returns its result.

The exception doesn't say why the call failed: an unrelated database error that arrives after the
cancellation is reported the same way, so read the inner exception before you repeat the call.

It doesn't say that nothing happened either. A cancelled rebuild can have written the new state
in your transaction, so roll that back. What your own code did outside the transaction stays done.
The save after `AppendAsync` is your call to EF, so you receive what EF throws.

## Not supported

- A worker, a schedule or a queue for rebuilds and projections.
- More than one inline state for a stream, snapshots, and catching up a state row that is behind.
- Deleting or branching a stream, removing old events, import and export.
- Pessimistic locks: a lost race shows at the save.
