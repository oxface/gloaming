# Inbox

This guide is for a module that receives messages. The inbox stores a delivery before you acknowledge its
transport, recognizes a repeat of it, and processes it later in one transaction with your business change.
It covers setup, intake, processing and what a handler must do; [inbox recovery](inbox-recovery.md) covers
failed deliveries.

The [PostgreSQL](../Gloaming.Messaging.Postgres/README.md), [SQL
Server](../Gloaming.Messaging.SqlServer/README.md) and [SQLite](../Gloaming.Messaging.Sqlite/README.md)
packages implement `IInbox<TStore>` and `IInboxProcessor<TStore>`. An inbox needs no outbox.

## Setup

Create the inbox table in the module's own migrations, from the storage package's DDL or its EF mapping.
Then register what this process does (PostgreSQL shown; the names of the others start with `AddSqlServer`
and `AddSqlite`):

```csharp
// To store deliveries:
services.AddPostgresInbox<RenderDbContext>(RenderDbContext.Inbox);

// To process them:
services.AddPostgresInboxProcessor<RenderDbContext>(
    RenderDbContext.Inbox, retryDelay: TimeSpan.FromSeconds(1));
services.AddInboxHandler<RenderDbContext, RenderExportHandler>("rendering.jobs");

// To run the processing in a hosted worker, on EF Core:
services.AddEfInboxTransactionSource<RenderDbContext>();
services.AddInboxWorker<RenderDbContext>("rendering.jobs", new WorkerPollingOptions());
```

`"rendering.jobs"` is the subscription: a lane within the table with one handler, which can read several
message contracts and producers. Your receiver chooses it; nothing derives it from a queue name or a
payload. The worker comes from the [hosting package](../Gloaming.Messaging.Hosting/README.md).

## Intake before acceptance

First check the delivery: that the transport binding belongs to the producer you assign, that you accept the
message name and version, and the tenant if you use one. The envelope checks only the technical shape; a
producer or tenant key proves nothing. Then store it, commit, and only then acknowledge:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(
    IsolationLevel.ReadCommitted, cancellationToken);
InboxReceiveResult result = await inbox.ReceiveAsync(
    transaction.GetDbTransaction(), "rendering.jobs", admittedMessage, cancellationToken);
await transaction.CommitAsync(cancellationToken);
// Only now acknowledge the broker, or return a successful HTTP response.
```

`ReceiveAsync` inserts at once, with SQL on your transaction, and never commits. It saves nothing else: when
the same transaction carries tracked changes of your context, save them before the commit. When the process
stops between the commit and the acknowledgement, the transport delivers again and intake recognizes it.

A delivery is identified by its subscription, producer and message ID, so two subscriptions can each store
the same message. Renaming a subscription or a producer makes old deliveries look new.

| Outcome | Meaning |
| --- | --- |
| `Queued` | The delivery is stored, once you commit. |
| `AlreadyReceived` | The same delivery is stored already, whether it is waiting, processed or dead-lettered. Acknowledge it, once you commit. |
| `InboxMessageConflictException` | The identity is stored with other content. Don't treat it as a repeat. |
| `JsonException`, before any SQL | The payload is longer than [the inbox's budget](../Gloaming.Messaging/README.md#payload-admission). Receiving it again can't help. |
| `DBConcurrencyException` | The identity is in use, but its row can't be read: row security hides it or, on PostgreSQL, retention keeps deleting it. The delivery isn't stored. Check the login's `SELECT`, or try again in a new transaction. |

Give an inbox that is fed by a PostgreSQL outbox a larger budget than the producer's ([payload size across a
hop](../Gloaming.Messaging/README.md#payload-size-across-a-hop)).

**What counts as the same content:** the message name, version, payload, tenant, correlation ID and
causation ID. Payloads are compared as JSON values, so the order of properties, whitespace, escapes and a
number written as `1.0` for `1` make no difference; the order of an array does. The trace context isn't
compared.

Each stored delivery has a `ReceiptId`, generated at intake. A repeat and a redrive keep it. Repeats are
recognized only as long as the row exists: after [retention](inbox-retention.md) or an operator's
[discard](inbox-recovery.md#discard-a-dead-letter) deletes it, the same message can be stored again, with a
new `ReceiptId`.

## Store several deliveries in one transaction

A receiver that reads in groups, such as a Kafka consumer, can call `ReceiveAsync` for each delivery of a
group on one transaction and commit once. What it stores then commits or rolls back together, and the
transaction holds its locks until the commit. On SQLite that is the write lock of the database, which a
[default transaction takes when it begins](../Gloaming.Messaging.Sqlite/README.md#transactions).
So keep a group small and do nothing slow while the transaction is open.

1. **Sort the group before the first call**, in the order of the inbox's primary key: subscription key,
   producer key, then message ID. Compare the keys ordinally and the message ID as
   `System.Data.SqlTypes.SqlGuid`, which is how SQL Server orders it; a `Guid` compares in another order.
   Ordinal text is the order of the keys on SQL Server because their columns have a binary collation and the
   library admits no key that the server would order differently. For the deliveries of one subscription:

   ```csharp
   var ordered = admitted
       .OrderBy(delivery => delivery.ProducerKey, StringComparer.Ordinal)
       .ThenBy(delivery => new SqlGuid(delivery.MessageId));
   ```

   On SQL Server an intake locks the gap in the key order into which its identity falls, until the commit, so
   transactions that take gaps in different orders
   [deadlock](../Gloaming.Messaging.SqlServer/README.md#deadlocks-to-expect), and in one order they queue. On
   PostgreSQL intakes of different identities don't wait for each other, but an intake of a delivery that
   another open transaction has stored does. Receivers that can hold the same records, as after a Kafka
   rebalance, therefore deadlock there too when their orders cross. Any order that all of them share is enough
   on PostgreSQL, so this one serves both. The order covers intake alone: other rows that the receiver writes
   in the same transaction can still close a cycle.
2. **Commit the database first, then the position.** Acknowledge nothing before the commit. Where the broker
   keeps a position, such as a Kafka offset, commit for each partition the offset after the highest one in the
   group, and only when every earlier record of the partition is stored, `AlreadyReceived` or deliberately kept
   elsewhere. The last delivery in the sorted order needn't have the highest offset.
3. **A conflicting delivery (`InboxMessageConflictException`) or an oversized one (`JsonException`) leaves the
   transaction usable.** Nothing of it is stored, and the other deliveries can go on. Put it where you keep
   refused records before you commit the position, which moves past it: a record that you only skip is lost. A
   record that you refuse before `ReceiveAsync`, such as one whose envelope is malformed, goes the same way.
4. **After any other exception, a cancellation included, roll back** the whole group. On PostgreSQL a
   statement that failed, or that was cancelled while it ran, has aborted the transaction. A commit can then
   return without an error and store nothing, so a receiver that goes on to commit its position loses every
   record of the group. On SQL Server a deadlock has already rolled the transaction back.
5. **After a rollback the records are still in your hands.** Store the whole group again in a new transaction,
   or seek each partition back to its first record of the group. Don't commit the position: a `Queued` from the
   transaction that rolled back stored nothing. If the group fails again, store its deliveries one by one, each
   in a transaction of its own. That shows which one fails, and the position of its partition stays before it.

## Separate local processing

One step processes up to `batchSize` deliveries, from 1 through 100, in your transaction. Use a fresh scope
for each step, as the hosted worker does:

```csharp
await using var scope = services.CreateAsyncScope();
var database = scope.ServiceProvider.GetRequiredService<RenderDbContext>();
var processor = scope.ServiceProvider.GetRequiredService<IInboxProcessor<RenderDbContext>>();
var handler = scope.ServiceProvider
    .GetRequiredKeyedService<IInboxHandler<RenderDbContext>>("rendering.jobs");
await using var transaction = await database.Database.BeginTransactionAsync(
    IsolationLevel.ReadCommitted, cancellationToken);
InboxProcessingResult result = await processor.ProcessAsync(
    transaction.GetDbTransaction(), "rendering.jobs", handler, batchSize: 1, cancellationToken);
await transaction.CommitAsync(CancellationToken.None);
```

The step locks the eligible deliveries. For one after another it sets a savepoint and calls the handler. Then
it marks the delivery as processed, or rolls back to the savepoint and records the failure. **Commit whenever
a result returns**, also for a failure: without the commit neither the work nor the recorded failure is
stored. When the step throws, roll back or dispose the transaction.

| `InboxProcessingResult` | The deliveries it counts, once you commit |
| --- | --- |
| `Processed` | The handler returned. Its effects, its new outbox messages and the completion commit together. |
| `FailuresRecorded` | The handler failed, or the stored row no longer forms an envelope. The handler's writes are rolled back and the failure is recorded. |
| `Outcomes` | Both. Zero means that no delivery could be locked at that moment. Others can wait for a later time or be in work. |

The delivery that has been available longest comes first, then the one received first. This is a preference,
not an order you can rely on.

The lock lasts through the handler until your commit. On PostgreSQL and SQL Server it is a row lock, and
other workers go on with other deliveries of the subscription. On SQLite it is the write lock of the
database, so [every other writer waits](../Gloaming.Messaging.Sqlite/README.md#limits). Each step also holds
a database connection. Keep handlers short.

### Process several deliveries in one transaction

With a size of 1, each delivery needs a lock statement and a commit of its own. A larger size shares both, and
one commit stores all outcomes. A failure takes back its own delivery's writes alone. In return:

- **All locks last until your commit,** those on the deliveries and those on every row that a handler changed.
  So the transaction takes as long as all its handlers together. Start with 10. A size above 100 is refused,
  because of these locks and because PostgreSQL gets slower for every session of the server once a transaction
  has more than 64 savepoints that wrote.
- **A step that throws takes everything back.** The outcomes that it already had are gone with your rollback,
  and those handlers run again. On SQL Server, [some errors of a
  handler](../Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql) end the transaction and have
  that effect; use a size of 1 when they are common.
- **One transaction serves all deliveries of the step.** What a handler sets for it, such as
  `set_config(…, true)` on PostgreSQL, stays set for the deliveries after it. A tenant that a handler sets
  there for row security is still set when the next handler starts. It can also hide the next delivery, and the
  step then throws instead of recording that delivery's failure. Use a size of 1 with such a handler, or fix
  one tenant before the transaction begins, as [under
  `UseRls`](../Gloaming.Messaging.Postgres/README.md#tenancy-and-row-security).
- **When you call `ProcessAsync` yourself, one handler and its scope serve all of them.** Keep nothing from one
  for the next. A scope's tenant or actor context can be initialized once. A handler that does so needs a size
  of 1 here: every later delivery would fail and be charged, also with the same tenant or actor. With a larger
  size, initialize the contexts before the transaction begins.
- **The hosted worker gives each delivery a scope and a handler of its own.** There a handler may initialize
  the tenant and the actor at any size ([what the worker does for each
  delivery](../Gloaming.Messaging.Hosting/README.md#process-several-deliveries-in-one-step)).
- **A cancellation between two handlers ends the step with the outcomes it has.** Commit them. The deliveries
  that are left stay eligible.

A delivery runs at most once in a step, also when its failure allows a retry at once. The hosted worker
processes one delivery in each transaction unless you register it with a batch size.

## What a handler must do

`HandleAsync` gets an `InboxDelivery` with the message and the step's transaction. It decodes the message,
establishes the tenant and the actor if it needs them (in [a scope that serves one
delivery](#process-several-deliveries-in-one-transaction)), and writes on that transaction. A reply is an
ordinary [enqueue](outbox.md#enqueue) on it. Returning means processed, so a request that your business
refuses is processed too; an exception means failed. With EF Core, derive from
[`EfInboxHandler<TContext>`](../Gloaming.Messaging.EntityFrameworkCore/README.md#ef-inbox-handlers), which
saves the tracked changes.

- **Never commit, roll back or replace the transaction.** That ends the savepoint too, so the step throws
  [`InboxFailureAccountingException`](inbox-recovery.md#what-commits-after-a-failure): what the handler
  committed stays, and the delivery stays unprocessed, without a recorded failure. On SQLite, a `COMMIT`
  sent as SQL text can leave the delivery [processed all the
  same](../Gloaming.Messaging.Sqlite/README.md#a-commit-sent-as-sql-text).
  On SQL Server, a `BEGIN TRANSACTION` sent as SQL text and left open makes the step [throw the same
  exception](../Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql), and nothing is stored.
  Savepoints of your own are fine, under names that don't start with `gloaming_`.
- **No effects outside the database.** They stay when the transaction rolls back. Enqueue a message instead.
- **Write on this transaction only.** Another context from the same scope isn't part of it.
- **Close every reader before you return.** On SQLite, an open reader of a writing statement such as
  `INSERT … RETURNING` makes the step roll the handler's writes back and record a failure. A commit
  while it is still open fails too, and then nothing is recorded.
  On SQL Server, a reader left open makes the step throw. With `MultipleActiveResultSets` the step can also
  return, and then [your commit fails](../Gloaming.Messaging.SqlServer/README.md#processing-steps) while the
  reader is still open. After either failure nothing is stored, no failure is counted, and the handler runs
  again.
- **Protect your own rows.** The locks cover the step's own deliveries. Two deliveries that change the same
  business row still need your constraint or version check.
- **Honour the token.** A handler that ignores it holds the lock and delays shutdown.

Rows stay until [retention](inbox-retention.md) deletes a processed one or an operator
[discards](inbox-recovery.md#discard-a-dead-letter) a dead letter. [Schema
compatibility](schema-compatibility.md) says how a handler reads older versions of a message. The [Delivery
sample](../samples/Delivery/README.md) is a complete receiver and worker.
