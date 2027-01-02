# Gloaming.EventSourcing

The contracts of an event-sourced aggregate, with a base class that keeps its version and new events, and the contract
of a committed event feed.

## When to use it

- Your aggregate decides and evolves without a reference to EF Core or a database.
- Application code loads, decides and appends through `IEventStore<TAggregate>`.
- You write a projection that runs on more than one database.

To store events, add
[Gloaming.EventSourcing.EntityFrameworkCore](../Gloaming.EventSourcing.EntityFrameworkCore/README.md). For the feed,
add the package of your database: [PostgreSQL](../Gloaming.EventSourcing.Postgres/README.md) or
[SQLite](../Gloaming.EventSourcing.Sqlite/README.md).

## Install

```bash
dotnet add package Gloaming.EventSourcing
```

It brings only [`Gloaming.AdoNet`](../../Gloaming.AdoNet/README.md).

## Example

```csharp
public sealed record Movement(int Amount);
public sealed record Balance(int Amount);

public sealed class Ledger(Guid id, long version, Balance? state)
    : EventSourcedAggregate<Balance, Movement>(id, version, state)
{
    public static Ledger Create(Guid id)
    {
        var ledger = new Ledger(id, 0, null);
        ledger.Move(10);
        return ledger;
    }

    public void Move(int amount) => ApplyChanges([new Movement(amount)]);

    // Applies events and asks no business rule: an event that was accepted once must still load.
    protected override Balance Evolve(Balance? state, IReadOnlyList<Movement> events) =>
        new((state?.Amount ?? 0) + events.Sum(item => item.Amount));

    protected override void ValidateCandidate(Balance candidate)
    {
        if (candidate.Amount < 0)
            throw new InvalidOperationException("Insufficient balance.");
    }
}
```

## Guides

- [The aggregate](#the-aggregate), [the store contracts](#the-store-contracts) and
  [a test for replay](#test-that-a-replay-gives-the-same-state).
- [Personal data in events](#personal-data-in-events): decide before the first event.
- [Committed event feed contract](#committed-event-feed-contract), and
  [how to run a projection with EF](../docs/maintenance.md#run-a-projection).

## The aggregate

A store needs `IEventSourcedAggregate<TEvent>`: `Id`, `ExpectedVersion`, `Version` and `PendingEvents`. Deriving from
`EventSourcedAggregate<TState, TEvent>` is optional. `TEvent` is any reference type, often an interface that several
records share; the library has no event base type.

The constructor takes loaded state at its version: version 0 has no state, a later version must have one. It creates
no event and asks no rule.

A method of yours decides, then calls `ApplyChanges(batch)` with the new events. `ApplyChanges` calls `Evolve(state,
batch)` once for the whole batch, then `ValidateCandidate` with the result. Only when both succeed do `State`,
`Version` and `PendingEvents` change. An empty batch changes nothing. `ExpectedVersion` stays the loaded version,
however many decisions follow.

- **States, events, `Evolve` and `ValidateCandidate` have no side effects.** When one of them fails the base keeps its
  own state, version and events, but it can't undo what your code changed elsewhere.
- **Refuse a gap, an unknown event or a wrong version** in `Evolve` if you like. That is not a business rule.
- **One aggregate belongs to one operation** and isn't used concurrently. Its new events are proposals until you
  commit: after a failed save or a rollback, discard it and load again.

| Exception | When |
| --- | --- |
| `ArgumentOutOfRangeException` | The constructor got an empty ID or a negative version. |
| `ArgumentException` | The constructor got state for version 0, or none for a later version. |
| `ArgumentNullException` | The batch or one of its events is null. |
| `OverflowException` | The version would overflow. |
| `InvalidOperationException` | `Evolve` returned null. |

What `Evolve` and `ValidateCandidate` throw passes unchanged.

## The store contracts

`IEventStore<TAggregate>` loads an aggregate for writing and appends its new events. `IAggregateRebuilder<TAggregate>`
computes a stream's inline state again from its events. Their signatures name no storage type, and
`Gloaming.EventSourcing.EntityFrameworkCore` implements both. A store reports a stream that isn't at the version that
the command expects with `StreamVersionMismatchException`, which has `StreamId`, `ExpectedVersion` and
`ObservedVersion`, null for a missing stream.

## Test that a replay gives the same state

An append stores the state computed in memory; a rebuild computes it from decoded events. The two differ when a member
is not serialized or `Evolve` depends on the batch size, and nothing reports it. Test it per aggregate: after each
decision, encode and decode the events, replay them and compare the result with the state read back from its row. Then
compare one batch with the same events applied one at a time.
[The stock position's test](../../../samples/Wholesale/Tests/Domain/StockPositionReplayTests.cs) does both.

## Personal data in events

Events are never changed or deleted, so decide how to erase personal data before you store the first event. Encrypt
the personal fields with a key per person before they enter an event, and delete the key to erase them. Encrypting
later does not reach events already stored. Inline state, outbox messages, audit rows, projections and backups can
hold further copies. `Evolve` and every reducer must accept a field that can no longer be decrypted. Gloaming supplies
no encryption.

## Committed event feed contract

A feed gives a module its own committed events across all streams of a fixed set of tables, in one order, and keeps
the progress of each projection beside them. `EventFeed` holds the read, the turn and the activation;
`PostgresEventFeed` and `SqliteEventFeed` implement it. Only Gloaming's database packages derive from it: its
protected members are public surface, but not an extension point.

| Guarantee | PostgreSQL | SQLite |
| --- | --- | --- |
| Feed position | One per committed source transaction | One per captured row |
| Order of positions | Commit order, behind a lock on the head row that is held until commit | Insert order under the single database writer |
| Order within a stream | The commit fails when a transaction leaves a gap or fills one later; its own inserts can come in any order | Capture refuses any version but the stream's next |
| A competing turn of the same generation | `Busy` at once | Waits for the write lock, then fails with the driver's busy error |
| A running turn | Excludes only its generation | Every writer of the database waits |
| A running activation | Also holds the feed's writers until its transaction ends | Every writer of the database waits |
| Row-level security | The source tables must not use it | Doesn't exist |

### Sources and the envelope

An `EventFeedSource` names an append-only table, the columns to copy (1 to 32), and which of them are the whole stream
key, the version and the whole primary key (a key has 1 to 8 columns). Key columns are text, UUID or integer; the
version is an integer. `EventFeedLocation(schema, feedId)` says where the feed's own tables are and gives the feed its
permanent identity. Every one of these names is 1 to 63 ASCII letters, digits or underscores and doesn't start with a
digit; the constructors throw `ArgumentException` otherwise.

**A trigger copies each inserted row,** whoever writes it, so writers need no registration, and only removing or
disabling the trigger bypasses it. The copy is one envelope: a JSON object with exactly the declared columns, in the
same form on every database. A reducer that reads only the envelope runs unchanged on both.

| Type | Envelope value |
| --- | --- |
| `Text` | JSON string |
| `WholeNumber` | JSON number, a 64-bit signed integer |
| `Uuid` | JSON string, lower-case hyphenated |
| `Timestamp` | JSON string in UTC with six fractional digits, `2026-12-20T01:02:03.123456Z`. PostgreSQL stores microseconds and rounds finer text input; SQLite truncates finer digits. |
| `Json` | The document as a JSON value. A database can change its whitespace, member order and number spelling, and PostgreSQL keeps only the last of repeated member names, so don't write them. |

`FeedEvent` also has the source name, the stream key and event key as JSON arrays, the version and the feed position.

### Reads

`ReadAsync(connection, transaction, cursor, limits)` runs on your open connection, inside one of its transactions or
in none, and returns one page, read in one snapshot with the feed's head. In a transaction that has captured rows of
its own that aren't committed, PostgreSQL throws `InvalidOperationException` and SQLite returns them, so don't read
there.

- **`FeedLimits`** bounds a page to 1 to 4,096 events and to the UTF-8 bytes of envelope text that you choose; other
  values throw `ArgumentOutOfRangeException`. The whole page is in memory.
- **A first event over the byte limit** throws `FeedEventTooLargeException` with its identity and size, and there is
  no progress. Read again with a limit that covers it.
- **An envelope with more than 65 nested containers** throws `InvalidDataException`, which names its position, source
  and version. That is a payload of 64 levels in the envelope's object.
- **`FeedCursor.Start(feedId)`** starts at the beginning, and a page's `Next` continues after it. Store its `Value`,
  and restore it with `FeedCursor.Parse`, which throws `ArgumentException` for null or blank text and
  `FormatException` for any other text that isn't a cursor. A cursor of another feed throws `ArgumentException`. Treat
  it as opaque, and don't take one from an untrusted caller: it can skip events.

### Turns

`ProjectNextAsync(transaction, generation, projection, limits)` runs one turn in your open transaction. It locks the
generation, reads the page after its checkpoint, calls your `IProjection.ApplyAsync` with the same transaction when
the page has events, and advances the checkpoint. The first turn of a generation creates the checkpoint.

| Status | Meaning | You |
| --- | --- | --- |
| `Applied` | The checkpoint advanced or was created. The page can be empty. | commit |
| `NoWork` | The checkpoint was at the head. Nothing was written. | roll back |
| `Busy` | PostgreSQL only: another turn or activation holds the generation. Nothing was written. | roll back |

Roll back after an exception too. What the reducer must keep to:

- **It writes rows that carry the generation,** in the turn's transaction, and can run again for the same events after
  a rollback. So it has no outside effects, and it appends no source events.
- **It doesn't end the transaction.** If it does, also when it begins another, the turn throws
  `InvalidOperationException` before the checkpoint advances. What it committed stays stored, and the next turn
  applies the same events again. One case on SQLite is
  [not noticed](../Gloaming.EventSourcing.Sqlite/README.md#the-sqlite-contract): a `COMMIT` sent as SQL text.
- **When it computes something else than before,** use a new generation and a new `DefinitionId`. A turn refuses
  another `DefinitionId` for an existing generation; it can't see changed code.

`ProjectionGeneration` takes a name, a generation and a definition ID, each nonblank, at most 256 characters and
without NUL. A turn or activation whose stored checkpoint isn't a cursor any more throws `InvalidDataException`, which
names the projection and generation.

### Activation

Readers join the active generation and its rows in one statement or one stable snapshot. `ActivateAsync(transaction,
name, generation, expectedActiveGeneration)` changes which one is active. It holds the feed's writers, checks that no
event lies after the generation's checkpoint, and changes the pointer only when it names the generation that you
expect, or none for null. Commit only `Activated`; roll back `AlreadyActive`, `NotCaughtUp`, `Conflict` and, on
PostgreSQL, `Busy`. `AlreadyActive` is returned also when newer events wait.

With EF, the [projection runner](../docs/maintenance.md#run-a-projection) owns the transaction, the save and the
commit of a turn or activation. Without it, you do.

## Not supported

- Loading or checking stored history in this package: it reads nothing.
- Discovered `Apply` methods, a registry of projectors and snapshots.
- Clearing or renumbering pending events, saving, retrying and sending messages.
