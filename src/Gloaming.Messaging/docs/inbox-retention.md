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

`SqlServerInboxRetention` and `SqliteInboxRetention` take the same arguments. The call needs no
registration, and an isolation level that [your storage
package](../Gloaming.Messaging/README.md#role-contracts) accepts. Run it from a scheduled job of your own.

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

- Receipts of the exact subscription and producer that were processed before the cutoff, the oldest first,
  at most `batchSize` (1 through 1000). Processed includes a request that your business refused.
- **A cutoff in the future isn't refused.** It deletes every processed receipt of the lane, batch by batch.
- Waiting and dead-lettered deliveries stay, however old they are, and so does one in work or redriven. So
  does one processed exactly at the cutoff. Business rows and outbox messages aren't touched.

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

## Authority

Authorize the subscription and producer in your own code. EF query filters don't apply; grants and row
security do, where the database has them.

On PostgreSQL the login needs `USAGE` on the schema, `DELETE` on the table, and `SELECT` on
`subscription_key`, `producer_key`, `message_id`, `receipt_id`, `processed_at` and `dead_lettered_at`. Use a
login of its own: intake, processing and redrive need no `DELETE`. That grant covers the whole table, so the
login could delete waiting deliveries with SQL of its own; row security can prevent that. Enabling it
affects every role that uses the table, so review what it does to intake, processing and redrive first. Run
it on the same Gloaming release as [the others that use the inbox](inbox-recovery.md#schema-and-grants).
