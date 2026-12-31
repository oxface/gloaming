# Inbox backlog

This guide is for a health check, a gauge or an operator's page that shows what an inbox still has to
process. One read counts the deliveries of every subscription, without changing any:

```csharp
services.AddPostgresInboxBacklog<RenderDbContext>(RenderDbContext.Inbox);

// Elsewhere, with an injected IInboxBacklog<RenderDbContext>:
await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
InboxBacklogSnapshot backlog = await inboxBacklog.ReadBacklogAsync(transaction, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

The names of the others start with `AddSqlServer` and `AddSqlite`. Without a registration, call
`PostgresInboxDiagnostics.ReadBacklogAsync(transaction, table, cancellationToken)` or its SQL Server or SQLite
counterpart, which sends the same statement. The read runs on your transaction, at an isolation level that
[your storage package](../Gloaming.Messaging/README.md#role-contracts) accepts, and throws when it fails: an
error never looks like an empty backlog.

## What the numbers mean

`ObservedAt` is the one database time that every row is compared with. `Subscriptions` has an entry for
each subscription with a waiting or dead-lettered delivery, in the database's order of the keys:

| Property | Meaning |
| --- | --- |
| `SubscriptionKey` | The subscription |
| `Waiting` | Not processed and not dead-lettered, those that a retry delays included |
| `Overdue` | The waiting ones whose available time has come |
| `DeadLetters` | Dead-lettered; not part of `Waiting` |
| `OldestWaitingAge` | The time since the oldest waiting delivery was received, or null when none waits |

- **A subscription without work has no entry.** Read a missing one as zero. The read doesn't know which
  subscriptions your workers serve, so a misspelled one looks like one without work.
- The age counts from the intake, through every retry and redrive, and a delayed delivery counts too. A
  delivery that keeps failing therefore shows in the age before it is dead-lettered.
- An overdue delivery can be in work at this moment: the row says nothing about an open step.
- The numbers can be out of date at once, and two reads share no snapshot.
- **On SQL Server with `READ_COMMITTED_SNAPSHOT` off, the counts aren't one committed state.** A delivery that
  moves during the read, for example from waiting to dead-lettered, can be counted twice or not at all. A
  later read corrects it, so [don't alert on one
  reading](../Gloaming.Messaging.SqlServer/README.md#row-versioning-timeouts-and-counts).
- The read sees your own uncommitted writes, so give monitoring a transaction of its own.
- The read counts the waiting and dead-lettered deliveries of the whole table. While they are few beside the
  processed ones, the indexes on them let the database pass over the processed ones. With a large backlog, or
  another plan, it can read the whole table, the retained history included. So choose the interval by the size
  of the table, and keep [retention](inbox-retention.md) running. On SQL Server each dead letter costs [a lookup
  more](../Gloaming.Messaging.SqlServer/README.md#keep-these-indexes).

## Authority

The read returns the subscription keys and no message, producer, tenant or failure text. It takes no
subscription, so whoever may call it sees every one: authorize that in your own code. EF query filters don't
apply; grants and row security do, where the database has them, and rows that they hide aren't counted.

On PostgreSQL a login needs `USAGE` on the schema and `SELECT` on `subscription_key`, `processed_at`,
`dead_lettered_at`, `available_at` and `received_at`.

## Health checks and gauges

The package registers no health check and no gauge, and has no threshold. The [example for the
outbox](outbox-observability.md#health-checks-and-gauges) and its advice apply here as well. One read covers
all subscriptions, so don't repeat it for each.
