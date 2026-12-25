# Projections

A projection is data derived from other data so that reading it is easy or fast. A stored one has to
be filled, watched and rebuilt, so take the first row that is good enough:

| Situation | Use | Age of the data |
| --- | --- | --- |
| A query is fast enough | A live query; for another module's data, [its Contracts](data-ownership.md#read-another-modules-data) | Current |
| The current state of one event-sourced aggregate | Its [inline state row](event-sourcing.md#read-and-rebuild) | Current: written with the events |
| Many streams of one module, or an expensive calculation over them | A projection on the [committed feed](#project-from-the-committed-feed) | Behind until the next turn |
| Another module's data, when calling it is too slow | A [copy filled from its messages](#keep-a-copy-of-another-modules-data) | Behind until the message is handled |

For example, Stock shows one item from its inline state and keeps the total per warehouse as a
projection on the feed. Orders keeps a copy of the item names for its order list.

## Rules for a stored projection

These hold for the last two rows of the table:

- **It can be deleted and rebuilt** from a source you can name. Data without such a source is
  business data, with backup and an owner.
- **No decision relies on it unless the data may be old.** Otherwise load the aggregate, or ask the
  module that owns the data.
- **Rebuild beside the old one, then switch.** Readers keep complete data meanwhile.
- **It records how far it has come,** where an operator can see it.
- **Its failures raise an alert,** and it is decided who repairs them.
- **Filling it [sends nothing](replay.md#no-outside-effects).**

## Project from the committed feed

The
[committed feed](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#committed-event-feed-contract)
gives a module its own stored events across all streams. Your worker runs one turn after another. A
turn passes a page of events to your reducer; its rows and the checkpoint commit together.

**Tables.** The projection's rows are in tables of your module, like
[its other rows](data-ownership.md#tables-and-migrations). The feed's own tables and triggers come
from a script that its package returns for your event tables. Review it, and run all of it in one
migration transaction.

**Rebuild.** Every output row carries the name of a generation. Fill a new generation from the
beginning while the old one keeps running, then activate it; activation refuses one that is behind.
Readers join the active generation in the same statement:

```sql
SELECT totals.warehouse_id, totals.quantity
FROM stock_feed.projection_active AS active
JOIN stock.warehouse_totals AS totals ON totals.generation = active.generation
WHERE active.name = 'warehouse-totals';
```

When the reducer computes something else than before, use a new generation and a new definition ID.
The feed refuses a changed ID in an existing generation, but cannot see changed code.

**Progress.** A
[documented query](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md#inspect-state-after-an-indeterminate-commit)
reads the checkpoint. It is opaque: do not calculate from it how many events are missing. Let the
reducer store the time of the last event it applied, from a declared source column, and show that.
It can also be old because nothing happened since; a turn then returns `NoWork`.

**Failure.** An event that the reducer cannot apply fails the turn, and the next turn meets the same
event. The feed cannot skip it, so the rows stay as they were until someone corrects the cause.

### Limits of the feed

The READMEs for
[PostgreSQL](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md)
and
[SQLite](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.Sqlite/README.md)
have the details; SQL Server has no feed.

- **One database** holds the events, the feed and the projection's rows.
- **Only append-only event tables,** in a set fixed at installation. A module without stored events
  keeps its live query, or subscribes to a [public event](events.md) of its own.
- **No row-level security on the event tables.** Installation refuses them, so events under tenant
  policies cannot feed a projection.
- **Writers wait.** On PostgreSQL, a slow transaction that appends events delays every other writer
  of the feed. On SQLite, a running turn delays every writer of the database.
- **Old events have no original order across streams.** Those stored before the installation come
  first, in a fixed order; the order in which they were committed cannot be recovered.
- **Old generations stay.** Nothing removes their rows for you.
- **Nothing is erased.** The feed keeps a second copy of the declared columns. Decide first how to
  [erase personal data](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#personal-data-in-events).

The Wholesale sample has no projection on the feed. The feed's own
[`FeedProjectionBehaviour`](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/tests/Behaviour/Feed/FeedProjectionBehaviour.cs)
is the compiled example, with a failed turn and a new generation built during live appends.

## Keep a copy of another module's data

The copy is a table of the module that reads it, with only the columns it needs, filled from the
owner's public events. [Replay](replay.md) says how to fill and rebuild it.

**Progress.** Messages arrive in any order, so the copy has no single position. Store the entity's
version and the time of the last applied message in each row.

**Failure.** With a failure policy, a message that cannot be applied becomes a
[dead letter](messaging.md#dead-letters) in the receiver's inbox. The others go on; only its entity
stays old.

Done: a test rebuilds the projection while changes arrive and gets the same rows; an operator sees
its progress and failures.
