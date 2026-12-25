# Fill or rebuild a copy of another module's data

A [copy](projections.md#keep-a-copy-of-another-modules-data) starts empty and may later need a
rebuild, for example for another column. The steps are the same inside one application and between
services.

## Why sending the old messages again does nothing

- **The inbox recognizes them** by subscription, producer and message ID, and
  [reports them as already received](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/inbox.md#intake-before-acceptance).
- **Deleting the receipts is not the way.** The messages then
  [run again](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/inbox-retention.md#what-expiry-means),
  also in a handler that sends mail.
- **They may be gone.** The outbox is not a history:
  [completed rows can be deleted](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/outbox-retention.md),
  and the library does not publish a completed message again.

A compacted Kafka topic whose record key is the entity's ID is not a source for a rebuild either.
Compaction keeps the last record of each key, and because
[the outbox does not keep order](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/outbox.md#dispatch),
that record [can hold an older state](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md#record-key).

So the producer offers its current state, and the receiver combines it with the changes that arrive
meanwhile.

## What the producer offers

- **A [public event](events.md#write-a-public-event) for each change,** with the resulting state and
  the entity's version.
- **An export:** a query in its Contracts that returns the current state page by page, ordered by
  entity ID. A row has the fields of the event, and its version is read in the same statement.
- **Deletion markers.** A deletion raises the version and is published like any change. The producer
  keeps the ID and version of what it deleted, and the export returns them too.

## The recipe

No sample or test in the Gloaming repository runs these steps together. The library's
[storage tests](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/tests/Behaviour/Storage/StorageBehaviour.Identity.cs)
show the inbox's part: a processed message is not handled again, but is new for another
subscription.

Orders rebuilds its copy of Stock's items:

1. **Add a new, empty table and a new subscription** that fills it, beside the old ones. Every
   publisher must deliver to the new subscription before step 2 begins, or a change can be missed.

   When the copy needs a new field, every instance of the producer must also publish it before
   step 2 begins. The new handler still stores deletions, but ignores a change without the field:
   the export already contains that change. If the value can be empty, publish it in a
   [new version](events.md#change-a-public-event) of the event and ignore the old version, because
   an optional field reads the same when it is missing and when it is empty.

2. **Read the export page by page,** and store each page in a transaction of Orders.
3. **Store exported rows and messages with the same statement,** which accepts only a newer version:

   ```sql
   CREATE TABLE orders.stock_items_v2 (
       item_id uuid PRIMARY KEY,
       version bigint NOT NULL,
       name text,                       -- NULL when deleted
       deleted boolean NOT NULL,
       applied_at timestamptz NOT NULL
   );

   INSERT INTO orders.stock_items_v2 AS stored (item_id, version, name, deleted, applied_at)
   VALUES (@item_id, @version, @name, @deleted, now())
   ON CONFLICT (item_id) DO UPDATE
   SET version = excluded.version, name = excluded.name,
       deleted = excluded.deleted, applied_at = excluded.applied_at
   WHERE stored.version < excluded.version;
   ```

4. **Compare with the producer.** Read the export again and compare IDs and versions. A difference
   that remains when all waiting messages are processed is an error.
5. **Switch the readers to the new table.** Then stop the old subscription and drop the old table.

The first fill is the same without the old table.

With that statement, export and messages can arrive in any order. Each message must hold everything
the copy takes from the entity, because an older one is skipped whole. The rebuild needs a new table
for the same reason: the old one already has every version, so a new column would stay empty.

### Deleted entities

Store a deletion as a row with `deleted = true`, which readers filter out. If the row were removed,
a page or a delayed message from before the deletion would insert the entity again. The export
returns markers because the deletion may be older than the new subscription.

Keep a marker for as long as an older message can still arrive, such as a dead letter redriven much
later. The producer keeps its markers as long. A marker holds only ID, version and time, no personal
data.

## No outside effects

Code that fills a copy sends nothing: no mail, no message, no call that changes something. It runs
again with every rebuild. Give the copy a subscription of its own, and put a handler that acts on
the same event in another one, which no rebuild replaces.

## When rebuilds are frequent

A receiver can also keep each accepted message in a table of its own and rebuild from there; the
first fill and a new field still need the export. Old message versions must then stay readable, and
personal data must be erased there too.

Done: a test applies export, messages and a deletion in different orders and always gets the same
rows; a rebuild sends nothing.
