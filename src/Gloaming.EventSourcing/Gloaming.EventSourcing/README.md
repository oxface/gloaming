# Event-sourced aggregate bookkeeping

This package-free core supports one bounded event-append capability and holds the
[committed feed contract](#committed-event-feed-contract). It has no EF, codec, tenancy, hosting
or module dependency; only the feed contract uses the shared framework's System.Text.Json and
ADO.NET base types. The write contract is
`IEventSourcedAggregate<TEvent>`: Id, captured ExpectedVersion, proposed Version and ordered
PendingEvents. Implementing it is required for the EF appender; inheriting the supplied
`EventSourcedAggregate<TState, TEvent>` is optional. `TEvent` is any reference type, typically
a consumer family interface over several concrete facts; no domain-event base or persistence
envelope is required.

The package also holds the storage-neutral application contracts. `IEventStore<TAggregate>`
loads an aggregate for writing and appends its pending batch, returning `EventAppendResult`.
`IAggregateRebuilder<TAggregate>` replays one stream into its inline state, returning
`AggregateRebuildResult`. Their signatures name no storage type, so application code that
loads, decides and appends depends on this package only; the EF package implements both. A store
reports a stream that is not at the command's expected version with this package's
`StreamVersionMismatchException` (`StreamId`, `Expected`, and `Actual`, null for a missing
stream), so a command maps a stale version to its own conflict result without a storage reference.

The base initializes already-loaded state at its observed version. Version zero requires
null state; positive versions require state. A consumer creation method can initialize at version
zero and apply its opening event. Initialization creates no pending facts and
never applies today's command eligibility to historical state. The optional EF store validates its captured header/inline state; consumers using other
readers remain responsible for state/version consistency and historical decoding/integrity.

Consumer aggregate methods decide eligibility, produce immutable facts, then call protected
`ApplyChanges(batch)`. The base snapshots the batch, checks nulls and version arithmetic,
invokes pure `Evolve(state, batch)` and validates its final candidate exactly once through
`ValidateCandidate`. Only a successful complete candidate changes State, Version and the
read-only pending collection. An empty decision changes nothing. ExpectedVersion stays fixed
across accepted decisions; PendingEvents retains their order.

```csharp
internal bool TryIssue(IReadOnlyList<StockIssue> issues, out decimal requested)
{
    var state = RequireOpen();
    Validate(issues);

    requested = issues.Sum(issue => issue.Quantity);
    if (requested > state.Available)
        return false;
    ApplyChanges(issues
        .Select(issue => (IStockPositionEvent)new StockPositionIssued(issue.Quantity))
        .ToArray());
    return true;
}

protected override StockPositionState Evolve(
    StockPositionState? state, IReadOnlyList<IStockPositionEvent> events) =>
    Apply(state, events);
```

ApplyChanges mutates accepted aggregate bookkeeping; Evolve calculates a candidate. Here
`Apply` is the aggregate's private reducer, and the aggregate's `FromHistory` factory
reconstructs history with it, without collecting pending facts or sharing business policy with
the library. Different projection state shapes retain their own reducers. The whole-batch hook
avoids repeatedly copying a growing collection for each fact.

`Evolve` applies facts and asks no business rule: a fact that was accepted once must still load.
Refusing a gap, an unknown event or a wrong version is not such a rule and stays.

An append stores the state computed in memory; a rebuild computes it from decoded events. The two
differ when a member is not serialized or `Evolve` depends on the batch size, and nothing reports it.
Test it per aggregate: after each decision, encode and decode the events, replay them and compare the
result with the state read back from its row. Then compare one batch with the same events applied one
at a time. [The stock position's test](../../../samples/Wholesale/Tests/Domain/StockPositionReplayTests.cs)
does both.

States/facts and consumer evolution/policy must be immutable and free of side effects. The
base preserves its own accepted state/version/pending after ordinary failures; it cannot
undo arbitrary consumer mutation or external effects. An aggregate belongs to one operation
and must not be used concurrently. Pending events are proposals until caller commit. Discard
the aggregate and context after persistence failure/rollback and load committed state for a
new decision.

The constructor throws `ArgumentOutOfRangeException` for an empty `Guid` identity or a negative
version and `ArgumentException` when state is supplied for version zero or missing for a positive
version.
`ApplyChanges` throws `ArgumentNullException` for a null batch or fact, `OverflowException`
when the version would overflow and `InvalidOperationException` when `Evolve` returns null.
Exceptions from consumer `Evolve` and `ValidateCandidate` propagate unchanged.

See the [EF store](../Gloaming.EventSourcing.EntityFrameworkCore/README.md),
[consumer aggregate](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionAggregate.cs)
and [core tests](../tests/EventSourcing.Tests/AggregateTests.cs).

## Personal data in events

Events are never changed or deleted, so decide how to erase personal data before you store the first
event. Encrypt the personal fields with a key per person before they enter an event, and delete the
key to erase them. Encrypting later does not reach events already stored. Inline state, outbox
messages, audit rows, projections and backups can hold further copies. `Evolve` and every reducer must
accept a field that can no longer be decrypted. Gloaming supplies no encryption.

## Committed event feed contract

The package also holds the committed feed's database-neutral contract: a feed over a fixed set of
consumer source tables that serves committed multi-stream reads, runs bounded transactional
projection turns and conditionally activates a projection generation. Each database package
implements it: [PostgreSQL](../Gloaming.EventSourcing.Postgres/README.md) and
[SQLite](../Gloaming.EventSourcing.Sqlite/README.md). `EventFeed` is an abstract base: it holds
the read, turn and activation sequences once, and each database package supplies their statements
as protected steps. Those steps are public surface but not an extension point: only Gloaming's
database packages derive `EventFeed`.

**Sources and the canonical envelope.** An `EventFeedSource` names an append-only table, its
declared `EventFeedColumn`s (one to 32), its complete stream key, its positive integer version
column and its complete primary key in declared order (one to eight columns each). Keys and the
version must be declared columns; key columns are text, UUID or integer, the version integer.
`EventFeedLocation(schema, feedId)` places the feed's own tables and names its permanent
identity. Schema, table, source and column names are nonblank identifiers of at most 63 ASCII
letters, digits or underscores, starting with a letter or underscore; the constructors throw
`ArgumentException` for the affected parameter otherwise.

Capture is a trigger on every database: each committed insert into a source is copied with no
application registration, so a writer cannot bypass the feed short of removing or disabling the
installed trigger. Each captured row
becomes one envelope, a JSON object holding exactly the declared columns, each rendered by its
`EventFeedColumnType` in the same form on every database:

| Type | Envelope value |
| --- | --- |
| `Text` | JSON string |
| `WholeNumber` | JSON number, a 64-bit signed integer |
| `Uuid` | JSON string, lower-case hyphenated |
| `Timestamp` | JSON string in UTC with six fractional digits, `2026-12-20T01:02:03.123456Z`; PostgreSQL stores microseconds, rounding finer text input, and SQLite truncates finer stored digits |
| `Json` | the document as a JSON value; a database may normalize its whitespace, member order and number spelling, and PostgreSQL keeps only the last of repeated member names, so producers must not repeat them |

A reducer that reads only the envelope therefore runs unchanged on every database. `FeedEvent`
also carries its source name, stream key and event key as JSON arrays, its version and its feed
position. Undeclared columns are not captured.

**Reads.** `ReadAsync(connection, transaction, cursor, limits)` runs on the caller's open
connection, optionally inside one of its transactions, and reads head and entries in one
snapshot. The transaction must not have captured rows it has not committed: PostgreSQL throws
`InvalidOperationException`, and SQLite returns them. `FeedLimits` bounds a page to 1 to 4,096
events and to the envelope text you choose, at least 1 byte, counted in UTF-8; it throws
`ArgumentOutOfRangeException` outside those ranges. The reader holds a page in memory, so the byte
limit is your memory decision. An oversized first event throws `FeedEventTooLargeException` with
its identity and size, and no progress; read again with a limit that covers it.
Envelopes nest at most 65 containers, a 64-level payload inside the envelope object; a deeper
retained envelope throws `InvalidDataException`, whose message names the event's position, source
and version. `FeedCursor.Start(feedId)` starts at the beginning, a page's `Next` resumes after it,
and `FeedCursor.Parse` restores a persisted `Value`; it throws `ArgumentException` for a null or
blank value and `FormatException` for any other value that is not a v1 cursor. A turn or activation
whose own checkpoint holds such a value throws `InvalidDataException`, which names the projection
and generation. A cursor is opaque progress, not authority: accepting a caller-chosen cursor can
skip facts. A cursor of another feed identity is refused with `ArgumentException`.

**Turns.** `ProjectNextAsync(transaction, generation, projection, limits)` runs one projection
turn on the caller's open transaction. It locks the generation against competing turns, creates
its checkpoint at Start on the first turn, refuses a retained different `DefinitionId`, reads one
page after the checkpoint, calls the consumer's `IProjection.ApplyAsync` with the same
transaction when the page holds events, and advances the checkpoint exactly. It returns `Applied`
with the page, also an empty one when the turn created the checkpoint or moved it past empty
positions; `NoWork` when the checkpoint already sat at the head; or, on PostgreSQL, `Busy` when
another turn or an activation holds the generation. The caller commits only an `Applied` result
and rolls back every other status or exception; `NoWork` and `Busy` wrote nothing. A reducer writes output qualified
by the generation in the turn's transaction; it must not end the transaction, append source facts
or perform external effects, and it may run again after a rollback. A reducer that ends the
transaction, whether or not it then begins another, fails the turn with
`InvalidOperationException` before the checkpoint advances; what it committed stays committed, so
the next turn applies the same events again. One case on SQLite is
[not noticed](../Gloaming.EventSourcing.Sqlite/README.md#the-sqlite-contract): a `COMMIT` sent as
SQL text.
`ProjectionGeneration`
names, generations and definition identities are nonblank, at most 256 characters and contain no
NUL.

**Activation.** `ActivateAsync(transaction, name, generation, expectedActiveGeneration)` fences
source writers, checks that no retained fact lies after the candidate's checkpoint and changes
the active pointer only when it names the expected generation. It returns `Activated`,
`AlreadyActive` (even after later appends), `NotCaughtUp`, `Conflict` or, on PostgreSQL while a
turn or another activation of the candidate holds its lock, `Busy`; commit only `Activated`. Readers join the pointer and
generation-qualified output in one statement, or one stable snapshot.

The [EF projection runner](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#committed-feed-projection-runner)
owns the scope, context, transaction, save and commit of a turn or activation for EF reducers,
and throws `CommitNotConfirmedException` when its commit is not acknowledged; without EF, the caller
owns them.

| Guarantee | PostgreSQL | SQLite |
| --- | --- | --- |
| Feed position | One per committed source transaction | One per captured row |
| Publication order | Commit order behind a head-row lock held until commit | Insert order under the single database writer |
| Stream order | Left to the source's constraints | Capture refuses any version but the stream's next |
| Competing turn of a generation | `Busy` at once | Waits for the write lock, then the driver's busy error |
| A running turn or activation | Excludes only its generation; activation fences capturing writers until its transaction ends | Holds the database writer: every writer waits |
| Row-level security | Sources must not use it | Not applicable |

Both feeds are proven by one [shared behaviour suite](../tests/Behaviour/Feed/EventSourcing.FeedBehaviour.csproj),
derived once by each database's test project.

## Not supported

- An implementation that loads, replays or validates stored history: the core fetches nothing.
- A general reconstitution engine, discovered `Apply` methods or a projector registry.
- Pending reset or rebase, automatic persistence, retry, a durability result, a transaction
  abstraction and messaging dispatch.
- Snapshot-plus-tail loading and persisted replay progress.
