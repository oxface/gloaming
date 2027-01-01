# Inbox retention

This guide is for the job that deletes processed receipts, and for choosing how long to keep them. Nothing
deletes them by itself, and there is no default age. One call deletes one batch of one subscription and
producer, in a transaction that you begin and commit:

```csharp
await using var connection = await maintenanceDataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
int deleted = await PostgresInboxRetention.DeleteProcessedBatchAsync(
    transaction, RenderDbContext.Inbox, "rendering.jobs", "exports", processedBefore,
    batchSize: 100, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

`SqlServerInboxRetention` and `SqliteInboxRetention` take the same arguments. For a job that names no
database and no table, register the call with `AddPostgresInboxRetention<TStore>(table)`, or its `AddSqlServer`
or `AddSqlite` counterpart, and take `IInboxRetention<TStore>`. Both forms need an isolation level that [your
storage package](../Gloaming.Messaging/README.md#role-contracts) accepts. Run it from a scheduled job of your
own, or register the [hosted worker](../Gloaming.Messaging.Hosting/README.md#delete-finished-rows) that repeats it.

## What expiry means

**After its receipt is deleted, an old delivery is accepted again and its handler runs again.** Until then
intake recognizes the repeat, however old the receipt is: passing the cutoff changes nothing by itself.
Deletion removes the content that a repeat is compared with, so the same message ID with other content is
accepted too. The new receipt has a new `ReceiptId` and starts its counts at zero, and a redrive that an
operator prepared for the old one doesn't apply to it.

So keep receipts longer than a repeat can take to arrive. Count the transport's redelivery and its
dead-letter queue, an outage of either side, redrives of the producer's outbox and a slow publisher. The
producer's own [retention](outbox-retention.md) says nothing about it. Keep reading old message versions as
well, even when no stored receipt has one.

Where a second execution would do harm at any age, protect the effect itself: a unique business key, or a
stored result of the operation. Rendering in the [Delivery sample](../samples/Delivery/README.md) has one
job per export for that reason.

## What it deletes

- A batch takes at most `batchSize` (1 through 1000) receipts of the exact subscription and producer that were
  processed before the cutoff, the oldest first. PostgreSQL and SQL Server skip receipts that they can't lock,
  [as described below](#running-it), so an older one can stay while newer ones go. Processed includes a
  request that your business refused.
- **A cutoff in the future isn't refused.** It makes every receipt already processed in the lane eligible for
  deletion.
- Waiting and dead-lettered deliveries stay, however old they are, and so does one in work or redriven. So
  does one processed exactly at the cutoff. Business rows and outbox messages aren't touched.

## Running it

- The result counts the rows deleted in your transaction. Commit each batch. On PostgreSQL and SQL Server, a
  batch can skip locked receipts and return fewer than `batchSize`, even zero, while eligible receipts remain.
  Repeat while the batch is full. After a short batch, try again on the next scheduled run.
- Keep the transaction short and use it for this batch alone. It holds its locks until it ends. See what can
  make it wait on [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#inbox-retention), [SQL
  Server](../Gloaming.Messaging.SqlServer/README.md#intake-and-retention) and
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#pauses-for-other-writers).
- An error or a cancellation throws, and nothing is retried. After a lost commit response, run the job again
  with the same cutoff.
- On PostgreSQL, deleted rows cost scan time until vacuum removes them.

## Authority

Authorize the subscription and producer in your own code. EF query filters don't apply; grants and row
security do, where the database has them.

On PostgreSQL the login needs `USAGE` on the schema, `DELETE` on the table, `SELECT` on `subscription_key`,
`producer_key`, `message_id`, `processed_at` and `dead_lettered_at`, and `UPDATE` on one column, such as
`last_redriven_at`, to lock rows. Use a login of its own: intake, processing and redrive need no `DELETE`.
That grant covers the whole table, so the login could delete waiting deliveries with SQL of its own; row
security can prevent that. Give the login [policies for `SELECT`, `UPDATE` and
`DELETE`](../Gloaming.Messaging.Postgres/README.md#inbox-retention) that admit the same processed receipts,
with `WITH CHECK (false)` on the one for `UPDATE`, and make sure that no other policy permits the change. A
receipt that the login can lock but not delete can fill a batch on every run. Without one of the three the
call deletes nothing and returns zero. Enabling row security affects every role that uses the table, so review
what it does to intake, processing and redrive first. Run retention on the same Gloaming release as [the
others that use the inbox](inbox-recovery.md#schema-and-grants).
