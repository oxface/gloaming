# Outbox retention

This guide is for the job that deletes dispatched messages. Nothing deletes them by itself, and there is no
default age. One call deletes one batch of one route, in a transaction that you begin and commit:

```csharp
await using var connection = await maintenanceDataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
int deleted = await PostgresOutboxRetention.DeleteCompletedBatchAsync(
    transaction, ExportDbContext.Outbox, "exports.render", completedBefore, batchSize: 100,
    cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

`SqlServerOutboxRetention` and `SqliteOutboxRetention` take the same arguments. The call needs no
registration, and an isolation level that [your storage
package](../Gloaming.Messaging/README.md#role-contracts) accepts. Run it from a scheduled job of your own.

## What it deletes

- Messages of the exact route that were dispatched before the cutoff, the oldest first, at most `batchSize`
  (1 through 1000).
- **A cutoff in the future isn't refused.** It deletes every dispatched message of the route, batch by
  batch.
- Waiting, leased and dead-lettered messages stay, however old they are. So does one dispatched exactly at
  the cutoff.

## Running it

- The result is the number of deleted rows, which takes effect when you commit. Zero doesn't prove that
  nothing is left: on PostgreSQL, a call that waited for another cleaner can delete fewer rows than it
  chose, or none.
- On PostgreSQL, concurrent calls can also deadlock, for example when their batch sizes or cutoffs differ:
  PostgreSQL then fails one of them, and you roll it back and repeat it.
- It can wait for locks of other transactions, and holds its own until your transaction ends. Keep the
  transaction short and for this alone. How it locks is stated per database ([SQL
  Server](../Gloaming.Messaging.SqlServer/README.md#intake-and-retention),
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#pauses-for-other-writers)).
- An error or a cancellation throws, and nothing is retried. After a lost commit response, just run the job
  again: it deletes what is left.
- On PostgreSQL, deleted rows cost scan time until vacuum removes them.

## What is lost with the row

- The message ID. A producer can then enqueue the same ID again, so never reuse one.
- The attempts, failures and redrives of the message.

Deletion doesn't stop a slow publisher that is still running. It can still deliver the message, but can't
change or recreate the row. So a receiver needs its [own protection against repeats](inbox-retention.md),
with an age that you choose apart from this one.

## Authority

Authorize the route in your own code. EF query filters don't apply; grants and row security do, where the
database has them.

On PostgreSQL the login needs `USAGE` on the schema, `DELETE` on the table, and `SELECT` on `message_id`,
`route_key`, `dispatched_at`, `dead_lettered_at`, `lease_token` and `lease_until`. Use a login of its own: a
dispatcher needs no `DELETE`. That grant covers the whole table, so the login could delete waiting messages
with SQL of its own; row security can prevent that. Enabling it affects every role that uses the table, so
review what it does to each producer, dispatcher and operator first.
