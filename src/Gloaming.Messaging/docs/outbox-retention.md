# Outbox retention

This guide is for the job that deletes dispatched messages. Nothing deletes them by itself, and there is no
default age. One call deletes one batch of one route, in a transaction that you begin and commit:

```csharp
await using var connection = await maintenanceDataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
int deleted = await PostgresOutboxRetention.DeleteDispatchedBatchAsync(
    transaction, ExportDbContext.Outbox, "exports.render", dispatchedBefore, batchSize: 100,
    cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

`SqlServerOutboxRetention` and `SqliteOutboxRetention` take the same arguments. For a job that names no
database and no table, register the call with `AddPostgresOutboxRetention<TStore>(table)`, or its `AddSqlServer`
or `AddSqlite` counterpart, and take `IOutboxRetention<TStore>`. Both forms need an isolation level that [your
storage package](../Gloaming.Messaging/README.md#role-contracts) accepts. Run it from a scheduled job of your
own, or register the [hosted worker](../Gloaming.Messaging.Hosting/README.md#delete-finished-rows) that repeats it.

## What it deletes

- A batch takes at most `batchSize` (1 through 1000) messages of the exact route that were dispatched before
  the cutoff, the oldest first. PostgreSQL and SQL Server skip messages that they can't lock, [as described
  below](#running-it), so an older one can stay while newer ones go.
- **A cutoff in the future isn't refused.** It makes every message already dispatched on the route eligible
  for deletion.
- Waiting, leased and dead-lettered messages stay, however old they are. So does one dispatched exactly at
  the cutoff.

## Running it

- The result counts the rows deleted in your transaction. Commit each batch. On PostgreSQL and SQL Server, a
  batch can skip locked messages and return fewer than `batchSize`, even zero, while eligible messages remain.
  Repeat while the batch is full. After a short batch, try again on the next scheduled run.
- Keep the transaction short and use it for this batch alone. It holds its locks until it ends. See what can
  make it wait on [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#outbox-retention), [SQL
  Server](../Gloaming.Messaging.SqlServer/README.md#intake-and-retention) and
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#pauses-for-other-writers).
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

On PostgreSQL the login needs `USAGE` on the schema, `DELETE` on the table, `SELECT` on `message_id`,
`route_key`, `dispatched_at`, `dead_lettered_at`, `lease_token` and `lease_until`, and `UPDATE` on one column,
such as `last_redriven_at`, to lock rows. Use a login of its own: a dispatcher needs no `DELETE`. That grant
covers the whole table, so the login could delete waiting messages with SQL of its own; row security can
prevent that. Give the login [policies for `SELECT`, `UPDATE` and
`DELETE`](../Gloaming.Messaging.Postgres/README.md#outbox-retention) that admit the same dispatched messages,
with `WITH CHECK (false)` on the one for `UPDATE`, and make sure that no other policy permits the change. A
message that the login can lock but not delete can fill a batch on every run. Without one of the three the
call deletes nothing and returns zero. Enabling row security affects every role that uses the table, so review
what it does to each producer, dispatcher and operator first.
