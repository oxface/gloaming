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
recognized only as long as the row exists: after [retention](inbox-retention.md) deletes it, the same
message can be stored again, with a new `ReceiptId`.

## Separate local processing

One step processes at most one delivery. Use a fresh scope for each, as the hosted worker does:

```csharp
await using var scope = services.CreateAsyncScope();
var database = scope.ServiceProvider.GetRequiredService<RenderDbContext>();
var processor = scope.ServiceProvider.GetRequiredService<IInboxProcessor<RenderDbContext>>();
var handler = scope.ServiceProvider
    .GetRequiredKeyedService<IInboxHandler<RenderDbContext>>("rendering.jobs");
await using var transaction = await database.Database.BeginTransactionAsync(
    IsolationLevel.ReadCommitted, cancellationToken);
InboxProcessingResult result = await processor.ProcessNextAsync(
    transaction.GetDbTransaction(), "rendering.jobs", handler, cancellationToken);
await transaction.CommitAsync(CancellationToken.None);
```

The step locks an eligible delivery, sets a savepoint and calls the handler. Then it marks the delivery as
processed, or rolls back to the savepoint and records the failure. **Commit whenever a result returns**,
also for a failure: without the commit neither the work nor the recorded failure is stored. When the step
throws, roll back or dispose the transaction.

| Result | Meaning, once you commit |
| --- | --- |
| `NoWork` | No delivery could be locked at that moment. Others can wait for a later time or be in work. |
| `Processed` | The handler returned. Its effects, its new outbox messages and the completion commit together. |
| `FailureRecorded` | The handler failed, or the stored row no longer forms an envelope. The handler's writes are rolled back and the failure is recorded. |

The delivery that has been available longest comes first, then the one received first. This is a preference,
not an order you can rely on.

The lock lasts through the handler until your commit. On PostgreSQL and SQL Server it is a row lock, and
other workers go on with other deliveries of the subscription. On SQLite it is the write lock of the
database, so [every other writer waits](../Gloaming.Messaging.Sqlite/README.md#limits). Each step also holds
a database connection. Keep handlers short.

## What a handler must do

`HandleAsync` gets an `InboxDelivery` with the message and the step's transaction. It decodes the message,
establishes the tenant if there is one, and writes on that transaction. A reply is an ordinary
[enqueue](outbox.md#enqueue) on it. Returning means processed, so a request that your business refuses is
processed too; an exception means failed. With EF Core, derive from
[`EfInboxHandler<TContext>`](../Gloaming.Messaging.EntityFrameworkCore/README.md#ef-inbox-handlers), which
saves the tracked changes.

- **Never commit, roll back or replace the transaction.** That ends the savepoint too, so the step throws
  [`InboxFailureAccountingException`](inbox-recovery.md#what-commits-after-a-failure): what the handler
  committed stays, and the delivery stays unprocessed, without a recorded failure. On SQLite, a `COMMIT`
  sent as SQL text can leave the delivery [processed all the
  same](../Gloaming.Messaging.Sqlite/README.md#a-commit-sent-as-sql-text).
- **No effects outside the database.** They stay when the transaction rolls back. Enqueue a message instead.
- **Write on this transaction only.** Another context from the same scope isn't part of it.
- **Close every reader before you return.** On SQLite, an open reader of a writing statement such as
  `INSERT … RETURNING` makes the step roll the handler's writes back and return `FailureRecorded`. A commit
  while it is still open fails too, and then nothing is recorded.
- **Protect your own rows.** The lock covers one delivery. Two deliveries that change the same business row
  still need your constraint or version check.
- **Honour the token.** A handler that ignores it holds the lock and delays shutdown.

Rows stay until [retention](inbox-retention.md) deletes the processed ones. [Schema
compatibility](schema-compatibility.md) says how a handler reads older versions of a message. The [Delivery
sample](../samples/Delivery/README.md) is a complete receiver and worker.
