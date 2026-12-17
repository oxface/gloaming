# SQL Server outbox and inbox storage

SQL Server storage for the [outbox and inbox roles](../Gloaming.Messaging/README.md#role-contracts)
over the caller's ADO.NET connection and transaction: enqueue, leased dispatch, deduplicated
intake, locked processing steps, dead letters, retention, backlog diagnostics and the tables'
DDL. The package references only `Gloaming.Messaging`: it uses the base ADO.NET types, and the
caller's `Microsoft.Data.SqlClient` connection supplies the driver. It references no EF,
transport, hosting or business contract. Plain SqlClient, Dapper and EF callers use the same
types. The [SQL Server suite](../tests/MessagingSqlServer.IntegrationTests/MessagingSqlServer.IntegrationTests.csproj)
proves it with Microsoft.Data.SqlClient against SQL Server 2022.

Each store can be constructed directly with a table identity and any dependencies it needs.
Constructing a store opens no connection, starts no worker and creates no table. DI is optional.

```bash
dotnet add package Gloaming.Messaging.SqlServer
```

An EF caller also selects [Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md)
for the dispatch connection and the EF inbox handler base. Polling workers come from the
optional [hosting package](../Gloaming.Messaging.Hosting/README.md).

The operations, results, failure accounting and recovery contracts are the same as on
PostgreSQL, and the [PostgreSQL package](../Gloaming.Messaging.Postgres/README.md) describes them
in full; its JSONB budget and row-security sections don't apply here. This page covers what
SQL Server changes. Both packages run one shared
[storage behaviour suite](../tests/StorageBehaviour/StorageBehaviour.cs).

## Tables

`SqlServerMessagingSchema.CreateOutboxTableSql(table)` and `CreateInboxTableSql(table)` return
the DDL as text: one `CREATE TABLE` with its database-clock defaults and check constraints,
followed by three filtered `CREATE INDEX` statements for pending claims, dead-letter reads and
retention. Nothing runs it. Copy the literal text into a migration you own, such as
`migrationBuilder.Sql(...)` in an EF migration, a DbUp script or a plain SQL file. The schema
must exist first: `CREATE SCHEMA` must be alone in its batch, so run it as its own statement or
use `migrationBuilder.EnsureSchema(...)`.

```csharp
Console.WriteLine(SqlServerMessagingSchema.CreateOutboxTableSql(new StorageTable("billing", "outbox")));
Console.WriteLine(SqlServerMessagingSchema.CreateInboxTableSql(new StorageTable("billing", "inbox")));
```

Check and default constraints and the primary key take SQL Server's generated names, and the
indexes take names that are unique per table (`ix_pending`, `ix_dead_letters`, `ix_dispatched`
or `ix_processed`), so several outbox and inbox tables can share a schema. The pending index's
keys are in the claim's `ORDER BY` order. Keep that order if you change the index: with the
keys reordered, workers stopped sharing the backlog in the suite (one worker claims while the
others find no work), most likely because a sort in the plan makes `UPDLOCK` hold every row the
claim reads and `READPAST` hide them from the other workers. Grants stay the consumer's.

The columns are those of the PostgreSQL tables with SQL Server types: `uniqueidentifier` ids,
`nvarchar(max)` text with an `ISJSON` check on the payload, `datetimeoffset(7)` times stored in
UTC from `SYSDATETIMEOFFSET()`, and `bigint` counts. The route, subscription and producer keys
are `nvarchar(200)` and failure codes `nvarchar(128)`, all under the binary collation
`Latin1_General_100_BIN2`.

## Identifiers

`StorageTable` keeps both names exactly as given. This package quotes each name in brackets
with `]` doubled, so names may contain any character `StorageTable` accepts. SQL Server identifiers hold at most 128
characters, so every constructor, registration method, DDL function and static operation
rejects a longer name with an `ArgumentException` before any database work.

## Transactions and isolation

| Operation | Takes | Requires | Commits |
| --- | --- | --- | --- |
| `SqlServerOutbox.EnqueueAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerOutboxDispatcher.DispatchNextAsync` | An open connection with no transaction on it | Begins its own ReadCommitted transactions | The dispatcher, per transaction |
| `SqlServerInbox.ReceiveAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerInboxProcessor.ProcessNextAsync` | The caller's transaction | ReadCommitted | The caller |
| Dead-letter `ListAsync`, `GetAsync`, `RetryAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerOutboxDiagnostics.ReadBacklogAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerOutboxRetention.DeleteCompletedBatchAsync`, `SqlServerInboxRetention.DeleteProcessedBatchAsync` | The caller's transaction | ReadCommitted | The caller |

ReadCommitted is SqlClient's and EF's default. Every operation rejects an ambient
`System.Transactions` transaction, and the ReadCommitted operations reject any other isolation
level, with `InvalidOperationException` before any SQL. SqlClient clears the connection of an
ended transaction, which the operations reject with `InvalidOperationException`.

The operations hold for `READ_COMMITTED_SNAPSHOT` on and off; the suite runs both. With it on,
plain reads see the last committed rows. With it off, SQL Server's default for a new database,
plain reads (dead-letter reads, backlog diagnostics) can wait for other
transactions' uncommitted writes to the table. Claims, processing steps and intake take their
own locks either way.

Commands set no `CommandTimeout`, so each inherits the connection string's `Command Timeout`
(SqlClient's default is 30 seconds). EF's command timeout setting doesn't apply to them. Lock
waits follow the session's `LOCK_TIMEOUT`.

## Locking

- **Claims** select the next eligible row `WITH (UPDLOCK, READPAST, ROWLOCK)` through the
  pending index and lease it in the same `UPDATE … OUTPUT` statement, in place of PostgreSQL's
  `FOR UPDATE SKIP LOCKED … RETURNING`. Completion and failure accounting lock the row with
  `UPDLOCK` and then recheck the lease token and expiry in the final `UPDATE`, as on PostgreSQL.
- **Processing steps** lock one eligible delivery `WITH (UPDLOCK, READPAST, ROWLOCK)` and hold it
  until the caller's transaction ends; another step skips it.
- **Intake** inserts only when no row has the identity, checked `WITH (UPDLOCK, HOLDLOCK)`. The
  key-range lock makes a concurrent intake of the same identity wait for the first transaction:
  it then compares with the committed row as any duplicate intake does, or inserts after a
  rollback. No unique
  violation is raised, and the package classifies no driver error. The lock also keeps retention
  from deleting the retained row before the comparison reads it. Intakes of identities with no
  row between them in the key order can wait for each other in the same way until one commits,
  and can deadlock (see [Differences](#differences-from-postgresql)).

## Differences from PostgreSQL

- **Key length.** Route, subscription and producer keys hold at most 200 UTF-16 code units, below
  the 256 that envelope admission accepts: two keys and the message id make the inbox's clustered
  primary key, which SQL Server limits to 900 bytes. Every operation refuses a longer key,
  trailing spaces included, with an `ArgumentException` before any SQL, so nothing is written and
  the caller's transaction stays usable. The parameter name is `message` for an envelope's route
  or producer key at enqueue and intake, `options` for a route selection (at registration too),
  and the key's own parameter elsewhere. A refusal named `message` is the message's fault, as an
  `ArgumentException` from envelope construction is: a receiver can reject the delivery without
  retrying it, and a failure policy can dead-letter a handler whose enqueue was refused. Other
  refusals name a key the consumer supplied, such as its subscription. The
  [key length tests](../tests/MessagingSqlServer.IntegrationTests/KeyLengthTests.cs) prove each
  entry point. PostgreSQL keys are unbounded text.
- **Trailing spaces.** Keys compare under a binary collation, so case and every other code point
  count, but SQL Server's `=` ignores trailing spaces under every collation: `orders` and
  `orders ` name one producer, one route or one subscription, and a dead-letter failure-code
  filter matches codes that differ only in trailing spaces. Reject or normalize trailing spaces
  in your own keys and codes. PostgreSQL compares them exactly.
- **Payload text.** The payload is stored as the envelope's JSON text, not normalized as JSONB.
  Intake compares a retained payload with the incoming one as JSON values in .NET
  (`JsonElement.DeepEquals`): member order, whitespace, escapes and number spelling don't make a
  difference, as with JSONB equality. Text metadata compares ordinally.
- **One intake observation.** The key-range lock keeps the retained row until the comparison
  reads it, so intake makes one insert-and-compare attempt and throws
  `System.Data.DBConcurrencyException` at once if the comparison finds no row. PostgreSQL
  retries up to three observations.
- **Intake deadlocks.** The key-range locks are held until the caller's transaction ends, so
  intakes of distinct identities can deadlock: two transactions that each take an intake, then a
  second intake in the key gap the other holds, wait for each other, and SQL Server ends one
  with error 1205 and rolls its transaction back. Other locks a transaction holds, such as its
  business writes, can close the same cycle. On PostgreSQL, intakes of distinct identities never
  wait for each other. Take one intake per transaction and keep the transaction short, and retry
  a 1205 failure with your own policy; the package classifies no driver error. The suite proves
  the deadlock.
- **Transaction-ending handler errors.** SQL Server ends the whole transaction for some errors:
  for example a deadlock, an error inside a trigger, or most errors while `XACT_ABORT` is on.
  The savepoint is then gone, so a processing
  step cannot charge the failure: it throws `InboxFailureAccountingException`, nothing is
  recorded, and the delivery is selected again by the next step. Keep `XACT_ABORT` off in inbox
  handlers, and bound handlers that can deadlock with your own retry policy. The suite proves the
  `XACT_ABORT` case.
- **Times.** Times keep SQL Server's 100 ns precision, where PostgreSQL keeps microseconds, but
  `SYSDATETIMEOFFSET()` advances in steps of the host clock (about 4 ms in the Linux image the
  suite runs), so work completed within one step shares a time. Retention deletes work
  completed strictly before its cutoff, so a cutoff read from the database clock just after a
  completion can equal that completion's time and keep the row. A lease or retry delay that
  would move a time past the year 9999 fails the statement.
- **Row security.** This package neither supports nor proves SQL Server row-level security;
  reads see what the login's permissions allow.

## Without EF

The store key is any type, here a `public sealed class Billing;` declared by the module:

```csharp
using Gloaming.Messaging;
using Gloaming.Messaging.SqlServer;
using Microsoft.Data.SqlClient;

var outbox = new SqlServerOutbox<Billing>(new StorageTable("billing", "outbox"));

await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
// Write the business change on the same transaction, for example with Dapper.
await outbox.EnqueueAsync(transaction, message, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Dispatch takes an open connection with no transaction on it, and the processing step the
caller's ReadCommitted transaction, exactly as the
[PostgreSQL examples](../Gloaming.Messaging.Postgres/README.md#without-ef) show with the
`SqlServer` types. The [plain SqlClient suite](../tests/MessagingSqlServer.IntegrationTests/SqlClientStorageTests.cs)
runs the shared behaviour suite this way, with no `DbContext` and nothing registered.

## With EF

Begin the transaction through the context so EF's transaction interceptors run, and pass
`GetDbTransaction()`; open the dispatch connection with `EfMessaging.OpenDispatchConnectionAsync`.
The [EF context suite](../tests/MessagingSqlServer.IntegrationTests/EfContextStorageTests.cs)
runs the shared behaviour suite through a SQL Server context, and the
[EF adapter tests](../tests/MessagingSqlServer.IntegrationTests/EfAdapterTests.cs) save an
`EfInboxHandler`'s tracked changes in a step begun by `EfMessaging.ProcessInTransactionAsync`. The
[PostgreSQL package](../Gloaming.Messaging.Postgres/README.md#with-ef) describes the EF path in
full.

## Registration

| Method | Binds | Lifetime |
| --- | --- | --- |
| `AddSqlServerOutbox<TStore>(table)` | `IOutbox<TStore>` | Scoped |
| `AddSqlServerOutboxDeadLetters<TStore>(table)` | `IOutboxDeadLetters<TStore>` | Scoped |
| `AddSqlServerOutboxDispatcher<TStore, TPublisher>(table, options)` | `IOutboxDispatcher<TStore>` | Scoped |
| `AddSqlServerInbox<TStore>(table)` | `IInbox<TStore>` | Scoped |
| `AddSqlServerInboxDeadLetters<TStore>(table)` | `IInboxDeadLetters<TStore>` | Scoped |
| `AddSqlServerInboxProcessor<TStore>(table, options)` | `IInboxProcessor<TStore>` | Scoped |

They behave as the [PostgreSQL registrations](../Gloaming.Messaging.Postgres/README.md#registration)
do.

## Failure codes and observability

Failure codes follow `MessagingFailureRules.IsCode`; the column holds 128 characters. Dispatch
and processing emit the `Gloaming.Messaging` activity source and meter, and log each failed
attempt through the logger passed to their constructor or, when registered,
`ILogger<SqlServerOutboxDispatcher<TStore>>` and `ILogger<SqlServerInboxProcessor<TStore>>`.
