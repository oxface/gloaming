# 0050: Messaging storage seam

Date: 2026-12-15. Status: Implemented. Command receipts, the ADO.NET pass over RLS and the feed,
the contract moves, PostgreSQL, SQL Server and SQLite storage without EF mappings, the Messaging
EF adapter and Messaging.Workflows on all three, and the provider-neutral EF suites outside
Messaging are in effect on `main` ([downstream cards](#downstream-cards)).

## Context

Gloaming is to support SQL Server and SQLite beside PostgreSQL, and data access without EF,
mostly Dapper. That is two axes: data access (EF, ADO.NET) and database (PostgreSQL, SQL
Server, SQLite). Six package sets must not follow from it, and each database package must stay
a standalone utility: no public provider interface that Gloaming calls.

This record settles the shape before any contract moves. Line references are to `main` at
`d335dabe`, where Messaging stands as follows:

- **The contracts sit in the EF package.** In `Gloaming.Messaging.EntityFrameworkCore`, 20 of
  37 files use no EF type. Nine interfaces use EF only for `where TDbContext : DbContext`: the
  type parameter is the key that names a module's store (`IOutbox.cs:8`, `IInbox.cs:7`,
  `IInboxHandler.cs:8`, `IInboxProcessor.cs:8`, `IOutboxDispatcher.cs:8`, and line 8 of both
  failure policies and both dead-letter readers). The review counted ten. Hosting references
  EF only for the same constraint (`OutboxWorker.cs:12`, `InboxWorker.cs:13`).
- **Dispatch, intake and processing are already ADO.NET.** `PostgresCommands.Create` builds a
  base `DbCommand` on the context's connection and transaction (`PostgresCommands.cs:12-23`);
  the dispatcher's claim, completion and accounting are such commands
  (`PostgresOutboxDispatcher.cs:173-393`), and so is inbox intake (`PostgresInbox.cs:36-90`).
  EF supplies the connection, the transaction and the table name, quoted through EF's
  `ISqlGenerationHelper` (`PostgresOutboxStorage.cs:19-22`).
- **The dead-letter readers are not.** The review said they issue only `DbCommand`s. Their
  retry does, but `GetAsync` and `ListAsync` are EF LINQ queries
  (`PostgresOutboxDeadLetters.cs:78-92`, `PostgresInboxDeadLetters.cs:99`,
  `DeadLetterPager.cs:73-93`), which is why they respect consumer query filters.
- **The produce side is EF-shaped.** `IOutbox.Enqueue` is synchronous and returns nothing
  (`IOutbox.cs:15`): `EfOutbox` adds a tracked row for the caller's later `SaveChanges`
  (`EfOutbox.cs:26-38`). A process-wide weak table remembers each row's message and
  transaction (`OutboxEnqueueRegistry.cs:11`), and a save guard checks the row before the
  save (`OutboxModelExtensions.cs:84-193`, registered by `AddOutboxValidation`). Workflows, due
  intents and contribution sets enqueue the same way and then inspect the tracked row
  (`EfWorkflow.cs:261`, `PostgresDueIntents.cs:186-217`, `PostgresContributionSets.cs:202`).
  Command receipts staged their result row the same way (`CommandReceiptAttempt.cs:31-52`, since
  removed by the receipts card below).

The [library test](../conventions/library-design.md) applies: the consumer can call each
operation with its own connection and transaction without registering anything, it runs only
when invoked or installed, each guard protects against something outside the consumer's
control, and schema stays the consumer's artefact.
[0049](0049-package-boundaries-without-friend-access.md) applies too: shared code is public API
in the lowest owning package, never a copy.

## Prototype

The two extremes were prototyped, and SQL Server as well, on the branch
[`test/storage-seam-prototype`](https://github.com/oxface/gloaming/tree/2ff490c992d5d32719fd3182ddbc3cfa724a580e/prototypes/storage-seam)
(code at `8458a314`, results at `2ff490c9`). The branch is evidence only and is never merged.

- `Seam.Contracts` stands in for the contracts moving into `Gloaming.Messaging` and references
  only `Gloaming.Messaging`. `Seam.Postgres`, `Seam.SqlServer` and `Seam.Sqlite` each reference
  `Seam.Contracts` and one driver; their `project.assets.json` files contain no EF package.
  `Seam.EntityFrameworkCore` references EF Core Relational and no driver or database package.
- They implement the outbox (enqueue, claim, publish outside any transaction, complete, failure
  accounting, lease fence), inbox intake and one processing step, and command receipts. Not
  prototyped: route selection, dead-letter readers, retention, diagnostics, telemetry, and the
  intake comparison that raises a conflict for different content under the same key.
- One behaviour suite of 15 facts (`Seam.Behaviour`, 651 lines) runs unchanged on all three:
  each database suite derives it once and supplies a harness of 90 to 101 lines.

One run at `8458a314`, each suite 15 of 15:

| Behaviour | PostgreSQL | SQL Server | SQLite |
| --- | --- | --- | --- |
| Dapper caller: business row and message, commit, then rollback | atomic | atomic | atomic |
| EF caller: save then enqueue and commit; enqueue then save and roll back | atomic | atomic | atomic |
| 4 workers, 200 messages | each once, 117 ms, spread [49, 50, 50, 51] | each once, 1129 ms, [50, 50, 49, 51] | each once, 1803 ms, [200, 0, 0, 0] |
| Publisher fails three times, policy dead-letters | 3 recorded, dead-lettered | same | same |
| Lease expires during publication | reclaim publishes, late completion `ClaimLost` | same | same |
| Inbox handler fails after a write | write rolled back to savepoint, failure counted | same | same |
| EF inbox handler in a transaction begun through EF | processed, no adoption | same | same |
| Receipts: 8 concurrent attempts on one key | 1 execution | 1 execution | 1 execution |
| Producer write while a 1500 ms inbox handler runs | waited 0 ms | 15 ms | 1655 ms |
| The same with a 1 s timeout and a 2500 ms handler | committed | committed | `SQLITE_BUSY` after 1051 ms |
| Duplicate message id | `DbException.SqlState` 23505 | `SqlState` null, `Number` 2627 | `SqlState` null, code 19/1555 |
| `CreateCommand().CommandTimeout` with 7 s in the connection string | 7 | 7 | 7 |
| EF LINQ `OrderBy` on `DateTimeOffset` | translated | translated | `NotSupportedException` |

Five mutations each turned their proof red: removing the receipt lock on each database (unique
violation on PostgreSQL and SQL Server, `database is locked` on SQLite), removing SQLite's
first-statement write lock from the inbox step, and removing SQLite's completion fence. Suites
started one container each on PostgreSQL (`postgres:18.6`, 56 MB sampled peak) and SQL Server
(`mssql/server:2022-latest`, which podman lists at 1.69 GB, 858 MB sampled peak, 27.8 s for
the run), and none on SQLite.

## Decision

### Produce side: one contract that writes on the caller's transaction

Enqueue inserts the row at once, on a transaction the caller passes in:

```csharp
Task EnqueueAsync(DbTransaction transaction, OutgoingMessage message, CancellationToken cancellationToken = default);
```

The same contract serves EF and non-EF callers. A Dapper caller passes its own transaction. An
EF caller begins its transaction through the context and passes `GetDbTransaction()`; in the
prototype the message committed with the saved business row and rolled back with it. No change
tracker, registry or save guard is involved.

Two other contracts were rejected:

- **Only the synchronous EF `Enqueue` that stages a tracked row.** It needs the outbox mapped in
  the EF model with each database's column types and defaults, so it needs EF-referencing
  packages per database (the six package sets). It also keeps the registry and save guard,
  which exist only to check the consumer's own tracked rows, and it gives a Dapper caller
  nothing.
- **Both: the staging `Enqueue` for EF callers beside `EnqueueAsync` for the others.** This
  keeps everything the first option needs and adds a second write path with its own proofs.
  The two produce the same row by different routes, which is a parallel rule for one input.
  The staging path would also be the only reason the outbox table stays in EF models, and the
  prototype's EF caller already commits and rolls back with `EnqueueAsync` on
  `GetDbTransaction()`, so it would buy EF callers only a synchronous call and one fewer round
  trip.

What it costs EF callers: enqueue becomes asynchronous, the insert is one more round trip
instead of joining the `SaveChanges` batch, and the message is written before the business
save. A caller that catches a failed `SaveChanges` and commits anyway now commits the message;
the contract states that the caller commits only when every write in the transaction succeeded.

Command receipts' `Retain` follows the same rule: it inserts on the caller's transaction.

Registration is optional and lives in each database package. The outbox is a plain object bound
to a table identity (`new PostgresOutbox<TStore>(table)` in the prototype), stateless, and
usable without any registration. A registration helper such as `AddPostgresOutbox<TStore>(table)`
only binds it under its key.

### Transactions and connections come from the caller

- **Operations that fit in one transaction take the caller's `DbTransaction`** and use its
  connection: enqueue, inbox intake, one inbox processing step, the dead-letter readers'
  `GetAsync`, `ListAsync` and `RetryAsync`, receipt acquire and retain. The caller commits.
- **The outbox dispatcher needs several transactions** (claim, then completion or accounting).
  It takes an open `DbConnection` with no transaction on it, never opens or closes it, and
  begins its transactions on it with ADO.NET. The prototype's dispatchers still opened a
  closed connection themselves, so this rule rests on the sources below, not on a run.
- **The inbox processing step runs in the caller's transaction.** The prototype's step locks
  one delivery, sets a savepoint, calls the handler, then either marks it processed or rolls
  back to the savepoint and records the failure, and returns `Processed`, `FailureRecorded` or
  `NoWork`. At `d335dabe` the processor began and committed its own transaction through EF
  (`PostgresInboxProcessor.cs:34-189`). A storage package that began the transaction with
  ADO.NET would force an EF handler to adopt it with `UseTransaction`, and the RLS interceptor
  refuses that: "Begin the RLS transaction through this DbContext"
  (`PostgresTenantInterceptor.cs:494-502`). With the caller's transaction, an EF handler uses
  its context as it is, which the prototype shows on all three databases.

The handler receives the message and the transaction (`InboxDelivery`, as in the prototype). A
Dapper handler writes on the transaction; an EF handler uses the context that began it.

**The dispatcher's transactions skip EF's transaction interceptors.** At `d335dabe` the
dispatcher began each transaction through the context (`PostgresOutboxDispatcher.cs:175,273,343`).
EF opened the closed connection for each one, so an RLS lane verified its login at that open
(`PostgresRowSecurityLaneInterceptor.cs:50-90`) and again when the transaction began
(`:92-142`). Under this record, the lane's per-transaction check and every other EF transaction
hook stop running for the dispatcher. Enqueue, intake and the processing step keep them,
because they run on a transaction the caller began through the context. For an EF caller the
open-time check remains: the EF adapter's connection body requires the context's connection to
be closed and opens it through the context. A lane therefore verifies the login before the
dispatcher receives the connection, and its record lasts until the connection closes
(`:267-287`). With the Hosting worker, each dispatch call resolves a fresh scope, so a
connection is opened and verified per call. The loss is acceptable for these reasons:

- The per-transaction check would catch two things within one dispatch call. One is a change
  of `current_user` on that connection (`SET ROLE`, `RESET ROLE`, `set_config('role', …)`);
  the dispatcher issues none of these, so only the consumer's own statements could. The other
  is a change to the login's attributes or grants from another session (`REVOKE`,
  `ALTER ROLE … BYPASSRLS`). That is the operator's change, and its window is one dispatch
  call. Neither is outside the consumer's control, which is what a guard must protect
  against (the library test above).
- The dispatcher's commands never reached the lane's command check. They are ADO.NET commands on
  the context's connection (`PostgresCommands.cs:18`), which EF's command interceptors don't
  see. Only the open and transaction checks reached them, and the open check stays.
- No tenant setting that the dispatcher uses is lost. On a `UseRls` context whose model selects
  RLS tables, transaction setup writes the operation's tenant
  (`PostgresTenantInterceptor.cs:110-116`, `:423-444`), so a tenantless dispatcher there already
  fails at its first transaction (`:377-378`), or at the open under
  `RlsScope.TransactionOrConnection` (`:64-69`). A dispatcher running inside a tenant operation
  no longer gets an EF-set tenant value at native transaction begin. The storage package neither
  provides nor consults EF mappings. A consumer may still map its own policy metadata, and the
  database enforces installed RLS policies under the caller's login. A dispatch lane must use a
  login and policies that authorize its intended rows without EF's transaction setup.
- A non-EF caller gets no lane check at all. The lane is an EF installation, and that caller's
  login is its own connection string.

Two shapes that keep the check were rejected:

- **A consumer delegate that begins each dispatcher transaction through the context.** EF's
  wrapper stays current after its native transaction ends (`ParticipationTransaction.cs:13-14`),
  so the delegate would also have to return the EF wrapper and the dispatcher would have to
  dispose it.
- **A callback after each ADO.NET begin.** The lane's verification is internal to its
  interceptor, so the callback would need it as new public RLS API.

Both add surface to repeat, within one dispatch call, a check whose remaining failures are the
consumer's own statements or the operator's changes.

Results follow decision B3 for the dispatcher as well: an accounted publication failure returns
`FailureRecorded`, and an exception means the outcome is unknown. The dispatcher's
"failures are exceptions" contract (`IOutboxDispatcher.cs:22`) and the Hosting worker's fault
handling (`OutboxWorker.cs:19-34`) change with it.

### What counts as a provider interface

A provider interface here is an interface or delegate through which Gloaming code drives a
database package's storage steps. None is introduced. The role interfaces (`IOutbox`,
`IOutboxDispatcher`, `IInboxProcessor` and the others) are operations the consumer calls
whole; a database package implements them, and the consumer chooses and registers that
implementation. The only Gloaming callers of a role are the optional parts the consumer
installs: the Hosting workers and Workflows, which today already call `IOutboxDispatcher` and
`IOutbox` the same way, as the dispatcher calls the consumer's `IMessagePublisher`. A Hosting
worker's connection or transaction delegate is likewise the consumer's own code; the EF adapter
only offers ready-made bodies for a context and calls neither Hosting nor a database package.

### The store key and what moves into `Gloaming.Messaging` (X1, X3)

The key is an unconstrained type parameter, `TStore`. It names one registration: table identity,
options, policy. Gloaming never resolves it to a context. EF consumers use their context type by
convention, so Umbrine's `IOutboxFailurePolicy<AccessDbContext>` stays a valid type and only its
`using` changes; others use any marker type (`DapperModule` in the prototype).

Into `Gloaming.Messaging`:

- the nine interfaces, unconstrained, with the result enums declared beside them
  (`InboxReceiveResult`, `InboxProcessingResult`, `OutboxDispatchResult`, `OutboxRetryResult`,
  `InboxRetryResult`). `IOutbox`, `IInbox`, `IInboxProcessor`, `IInboxHandler`,
  `IOutboxDispatcher` and both dead-letter readers take the transaction or connection as above;
  the failure policies keep their members;
- the EF-free types they use: `InboxDelivery` (the message and the transaction an inbox handler
  receives), both options types, the failure decisions and failures, the dead-letter records,
  pages and queries, the two accounting exceptions, `OutboxCompletionException`,
  `OutboxBacklogSnapshot` and `MessagingFailureCodes`;
- `StorageTable`, the validated schema and table identity;
- the shared rules that each database package calls and that never call back:
  `MessagingFailureRules` normalizes failure decisions and validates retry delays;
  `RetainedEnvelope` rebuilds retained envelopes through current admission;
  `DeadLetterPageRequest` admits a dead-letter page query and encodes its continuation, while
  each database package keeps the paging SQL; `MessagingStorageRules` admits dispatcher and
  processor options and retention batch sizes;
- the continuation contracts `IWorkflow<TStart, TState>`, `WorkflowKey`,
  `WorkflowSnapshot<TState>` and `WorkflowStatus`, which already use only `IncomingMessage` and
  keep their namespace.

`EfOutbox`, `OutboxEnqueueRegistry`, both save validators and both capability registrations are
deleted with the contract moves: enqueue and intake write with SQL at once, so Gloaming stages no
row for a later save to check.

The PostgreSQL stores use the table identity, query dead letters with SQL and provide DDL text
for consumer-owned migrations. The library no longer provides `OutboxMessageRecord`,
`InboxMessageRecord`, `ConfigureOutbox`, `ConfigureInbox` or their PostgreSQL variants.
Consumer models may still map their own read views or policy metadata; storage never consults them.

**Hosting becomes EF-free** and is renamed `Gloaming.Messaging.Hosting`. Its workers resolve the
role in a fresh scope, as today, and take one consumer-supplied delegate with BCL types that
yields the open connection (outbox) or runs one step in a transaction (inbox). The processing
step takes its handler as an argument, so Hosting, the one part that resolves keyed handlers
from DI, also takes the three registration helpers `AddOutboxFailurePolicy`,
`AddInboxFailurePolicy` and `AddInboxHandler`. `Gloaming.Messaging` stays free of DI.

### Packages: one storage package per database, one thin EF adapter

| Package | References | Contents |
| --- | --- | --- |
| `Gloaming.Messaging` | `Gloaming.Json` | Envelopes, publisher, instrumentation, and the contracts and rules above. |
| `Gloaming.Messaging.Postgres` | `Gloaming.Messaging`, Npgsql | Outbox, dispatcher, inbox, processing step, dead letters, retention, diagnostics and DDL text. |
| `Gloaming.Messaging.SqlServer` | `Gloaming.Messaging` | The same for SQL Server, on the base ADO.NET types: the caller's SqlClient connection supplies the driver. |
| `Gloaming.Messaging.Sqlite` | Microsoft.Data.Sqlite | The same for SQLite. |
| `Gloaming.Messaging.EntityFrameworkCore` | EF Core Relational | The thin adapter: the context's native transaction (requiring an explicit EF transaction), opening its closed connection through EF for the dispatcher, an EF inbox handler base that checks the delivery's transaction is the context's and saves, and the Hosting delegate bodies. It references no database package. |
| `Gloaming.Messaging.Hosting` | Hosting and DI abstractions | The workers and the three registration helpers, renamed from `Gloaming.Messaging.EntityFrameworkCore.Hosting`. |

Dapper needs no package: it is the consumer's extension methods on the same connection, and the
storage packages don't reference it.

`Gloaming.Messaging.EntityFrameworkCore.Postgres` keeps only what stays PostgreSQL- and EF-only
for now: due intents and contribution sets, which check their mapping with
`ProvidedTable.RequireMapping` from `Gloaming.Messaging.EntityFrameworkCore`. Due intents,
contribution sets and recurrence take the consumer's `IOutbox<TStore>` and call it on the
context's transaction; they do not need a direct dependency on `Gloaming.Messaging.Postgres`.
Workflows stays provider-neutral EF (`Gloaming.Messaging.Workflows.EntityFrameworkCore`),
enqueues through
`IOutbox<TStore>` on the context's transaction, and keeps its JSON column type parameter
(`WorkflowModelBuilderExtensions.cs:9-18`); it runs on all three databases.

The repeated part: each database package writes its own dispatch and processing sequence, about
40 lines in the prototype and about 90 in today's dispatcher once instrumentation, logging and
exception wrapping are counted (`PostgresOutboxDispatcher.cs:52-139`). The statements and
transaction steps differ per database (row locks and `SKIP LOCKED`, `UPDLOCK` and `READPAST`, a
database write lock), so this is each database's own code, not one mechanism copied; the rules
are shared as public API. The alternative, a sequencing helper in `Gloaming.Messaging` that takes
each storage step as a delegate, would be a provider interface and is rejected.

**Schema.** Each database package publishes its DDL as SQL text for a table identity. The
consumer puts the literal SQL into a migration it owns: `migrationBuilder.Sql(...)` for EF, or a
DbUp or plain SQL script. The function exists to generate that text, not to run at startup.

### The save guard without EF

A non-EF store gets no save guard and needs none. Writes happen on the caller's transaction
immediately, so no staged row waits for a later save that Gloaming would have to check. What
remains guards against things outside the consumer's control:

- table constraints in the published DDL;
- the dispatcher's lease fence against concurrent workers and crashes (prototype: a late
  completion after reclaim returns `ClaimLost`);
- the driver's refusal of an ended transaction. After commit, Npgsql keeps
  `DbTransaction.Connection` and refuses the command ("Transaction is already completed");
  SqlClient and Microsoft.Data.Sqlite clear it, which the storage package's null check rejects.

For EF consumers the save coordinator loses the `outbox` and `inbox` capabilities and command
receipts' staged participation. It stays for the capabilities that still stage tracked rows.

### ADO.NET convention

Every package that issues raw SQL follows these rules:

1. **Base types.** Commands come from `DbConnection.CreateCommand()` with `DbParameter`s.
   Driver types appear only where the base API cannot express the need: error codes (rule 4),
   and PostgreSQL mechanisms such as RLS and the feed, where `NpgsqlCommand` and
   `NpgsqlDbType` are legitimate.
2. **One timeout rule.** Storage never sets `CommandTimeout`, so every command inherits the
   driver's connection-string default (`Command Timeout` in Npgsql and SqlClient, `Default
   Timeout` in Microsoft.Data.Sqlite; 7 on all three in the prototype). This replaces "the
   context's timeout or 30 seconds" (`PostgresCommands.cs:21`) and the context's timeout the
   feed's command helper used to copy. Commands that EF itself issues, such as a projection's
   output save, keep EF's timeout. An EF consumer that sets EF's timeout sets the connection
   string too.
3. **One quoting rule per database**, applied to a validated table identity by every package on
   that database. On PostgreSQL the rule is `NpgsqlCommandBuilder.QuoteIdentifier`, which every
   PostgreSQL package calls (RLS and the feed in `RlsCommands.cs` and `FeedStorage.cs`); on SQL
   Server it is brackets with `]` doubled, on SQLite double quotes with `"` doubled. Each SQL
   Server and SQLite package implements its rule in one private function
   (`SqlServerCommandReceipts.Quote`, `SqlServerSql.Quote` in Messaging): the Messaging package
   references no driver, so it cannot call SqlClient's `SqlCommandBuilder.QuoteIdentifier`, and
   these packages share no SQL dialect code. The prototype's table names contain `"` and `]`.
   It replaces EF's `ISqlGenerationHelper` in Messaging.
4. **One public error classifier per database package that classifies errors** (`PostgresErrors`,
   `SqlServerErrors`, `SqliteErrors`). `DbException.SqlState` identifies a unique violation only
   on Npgsql; it is null on SqlClient (`Number` 2627 or 2601) and Microsoft.Data.Sqlite (code 19,
   extended 1555 or 2067). The command-receipt stores and the Messaging storage packages classify none: they make no
   retry or outcome decision on a database error and let the driver's exception propagate, so
   they have no classifier. Inbox intake avoids the unique violation instead: `ON CONFLICT` on
   PostgreSQL, an `UPDLOCK, HOLDLOCK` existence check on SQL Server, whose key-range locks can
   deadlock intakes of distinct identities (Consequences).
5. **No EF raw SQL** (`ExecuteSql…`, `FromSql…`, `SqlQuery…`) in storage that serves non-EF
   callers. That removes it from command receipts (`PostgresCommandReceipts.cs:70` and its LINQ
   read). Due intents, contribution sets and recurrence serve only EF callers for now and keep
   theirs (`PostgresDueIntents.cs:102,134,290`, `PostgresContributionSets.cs:224`,
   `PostgresRecurringIntents.cs:257`).
6. **Database time from the database**: `clock_timestamp()` on PostgreSQL,
   `SYSDATETIMEOFFSET()` on SQL Server, and on SQLite the host clock as integer Unix
   milliseconds, which SQLite keeps constant within one statement step.
7. **Type mapping stays in the database package.** Microsoft.Data.Sqlite binds `Guid` as TEXT:
   the prototype's first SQLite run failed against `BLOB` id columns in a `STRICT` table. JSON
   is text with `json_valid` on SQLite and `ISJSON` on SQL Server, and `jsonb` on PostgreSQL.
8. **Isolation is the package's own rule**, checked on the base API where it matters
   (PostgreSQL and SQL Server intake and processing require `ReadCommitted`; SQLite takes the
   write lock with its first statement).

RLS and the feed are PostgreSQL mechanisms by nature, so both keep `NpgsqlCommand` and bind
`NpgsqlDbType` where a value needs it. On `main` each builds every command it issues through one
internal helper that sets no `CommandTimeout` (`RlsCommands.Command`, `FeedStorage.Command`) and
quotes every identifier through `NpgsqlCommandBuilder.QuoteIdentifier` (`RlsCommands.Quote`,
`FeedStorage.Quote`). Two changes moved commands onto the driver's timeout. RLS policy deployment
(`TenantRowSecurityInventory.ApplyAsync`) runs its DDL through the RLS helper instead of EF raw
SQL, and the feed's helper stopped copying the context's timeout onto its commands: reads, the
checkpoint statements of projection turns and activation, and the projection output
verification. A projection's output rows are still saved by EF's `SaveChanges`, which keeps EF's
timeout, as does any EF work in the consumer's callback. The output verification also stopped
quoting through EF's `ISqlGenerationHelper`, which leaves an identifier bare when PostgreSQL
doesn't need quotes; Npgsql always quotes, so the text differs but names the same objects.
Neither package classifies database errors, so rule 4 gives them no classifier. The `DbCommand`
parameters in RLS belong to EF command-interceptor overrides, which receive EF's commands; the
package constructs none.

### Provider test seam

One behaviour suite lives in a non-packable test-support library as abstract xUnit classes.
Each database has its own suite project, derives each class once and supplies a harness:
connections, DDL, constructors of that database's stores, and a few capability flags such as
"single writer". No source file is linked. xUnit v3 discovered the inherited facts in each
deriving assembly (15 in each of three in the prototype).

Cost: the shared suite is written once, plus about 90 to 100 lines of harness per database.
PostgreSQL and SQLite suites are Fast projects (`.Tests`), with one PostgreSQL container and
none, which keeps [0039](0039-test-suites-and-ci-layers.md)'s "at most one shared PostgreSQL
container" rule. The SQL Server suite is a Library project (`.IntegrationTests`), which 0039
gives to "anything slow": its one container is a 1.69 GB image, used 858 MB at the sampled
peak (Microsoft requires 2 GB of memory for it) and took 27.8 s in the one recorded run. The
provider-neutral EF suites use the same pattern with an EF harness that supplies provider
options.

### SQLite limits

Guaranteed, as on the other databases: enqueue is atomic with the caller's writes; each message
is published at least once and completed once under concurrent workers; the lease fences late
completion; failures are counted and dead-lettered; a receipt key executes once.

Not guaranteed:

- **No parallel dispatch.** Every claim, completion and accounting step is a write transaction
  on one database lock, so workers serialize and can starve: with four workers one took all
  200 messages (1803 ms, against 117 ms on PostgreSQL). One worker per database is the
  supported setup.
- **An inbox handler blocks every other writer** for as long as it runs, business writes
  included. A producer waited 1655 ms behind a 1500 ms handler; with a 1 s timeout it failed
  with `SQLITE_BUSY`. The wait is bounded by the connection-string timeout.
- **One host.** The database clock is the host clock, and file locking needs a local file
  system.
- **Any open default transaction holds the write lock.** Microsoft.Data.Sqlite's default
  `BeginTransaction()` begins `IMMEDIATE`; only `deferred: true` defers it, and
  `BeginTransaction(IsolationLevel.ReadUncommitted)` implies that
  (`SqliteConnection.BeginTransaction(IsolationLevel)` and `SqliteTransaction` in 10.0.16). EF's
  SQLite provider begins through that call (`RelationalConnection` in EF Core Relational
  10.0.16). So a producer's or handler's open transaction blocks every other writer from
  `BEGIN` on, before it issues a statement: in the prototype another writer failed with
  `SQLITE_BUSY` after 1052 ms behind an idle default transaction
  (`DefaultBeginTransactionAndTheWriteLock`; it committed in 1 ms on PostgreSQL and 10 ms on
  SQL Server).
- **The first-statement lock can still fail.** The harness's ADO.NET caller transactions begin
  `deferred: true` (`SqliteStorage.cs:37-39`); its EF cases begin `IMMEDIATE`
  (`StorageBehaviour.cs:88,98,336`). No prototype case reads in a deferred transaction before
  the call. If a deferred caller has already read, the operation's first statement must upgrade
  that read transaction to a write one, and SQLite refuses the upgrade with `SQLITE_BUSY`
  (`SQLITE_BUSY_SNAPSHOT` once another connection has committed since the read began; waiting
  doesn't help, because only a new transaction gets a new snapshot). The SQLite suite's
  `SingleWriterTests` runs it: after another connection's commit the enqueue fails with extended
  code 517 and writes nothing, and without that commit the same caller enqueues. The operation
  fails closed: nothing is written and no message runs twice, but it doesn't succeed, and the
  caller retries in a new transaction.

The package takes the write lock with the first statement of every operation that reads before
it writes. Without it, the mutation failed with `database is locked` (error 5), as SQLite
documents for a deferred WAL transaction that cannot upgrade after reading. In
`Gloaming.Messaging.Sqlite` that operation is the inbox processing step; enqueue, intake,
retry and retention write first, and the dispatcher begins its own transactions `IMMEDIATE`.
Removing the step's lock lets a competing writer commit while a handler runs in a deferred
transaction, which `SingleWriterTests` refuses. The consumer sets WAL journal mode; the DDL
doesn't.

Storage reads times as integers with SQL. EF LINQ cannot order or compare `DateTimeOffset` on
SQLite, which is one more reason the dead-letter readers become SQL.

### Command receipts per database

- PostgreSQL: `pg_advisory_xact_lock` on a hash of the table identity and full key, as today.
- SQL Server: `sp_getapplock` with `@LockMode = 'Exclusive'` and `@LockOwner = 'Transaction'`
  on a hashed resource name of the full key (the limit is 255 characters). Application locks
  belong to the database, and the name leaves out the table: SQL Server resolves a table name
  through the database collation and ignores trailing spaces, so a hash of the spelling would
  give one table several locks. Receipt tables in one database share the lock space.
- SQLite: the database write lock, taken by the first statement.

All three release with the caller's transaction. In the prototype, eight concurrent attempts on
one key executed once on each database; without the lock, PostgreSQL and SQL Server failed with
a primary-key violation and SQLite with `database is locked`.

Packages: `Gloaming.CommandReceipts` for the EF-free key, content and conflict types, and
`Gloaming.CommandReceipts.Postgres`, `.SqlServer` and `.Sqlite`.
`Gloaming.CommandReceipts.EntityFrameworkCore.Postgres` is removed, so the package contract
[0023](0023-logical-command-receipts.md) names changes, and so does its decision to stage the
receipt beside the business changes. The core package exists
because the three database packages share those types and the receipt rules (0049): the text
rule for comparison input and results, and the replay decision. Each database package keeps its
own SQL, lock and type mapping.

### Scope (Y2)

In tier 1: the provider-neutral EF packages on all three databases; outbox, inbox and command
receipts on all three; the non-EF path on PostgreSQL. The storage packages reference no EF on
any database, and the shared suite runs its non-EF cases on all three; tier 1 documents and
samples the Dapper path only on PostgreSQL.

Out, each waiting for its own decision: row security on SQL Server, and due intents,
contribution sets, recurrence and the event feed on SQL Server, on SQLite and without EF.

## Consequences

- The PostgreSQL inbox and outbox no longer depend on EF mappings. Consumers apply the published
  DDL in their own migrations and own any EF mappings they keep for read views or policy metadata.
- Dead-letter reads use SQL and do not apply EF query filters. Database row security still applies.
  A consumer that previously relied on EF filters for tenant-scoped recovery must verify equivalent
  PostgreSQL row policies under its recovery login or use separate tenant stores.
- The inbox processor no longer owns its transaction. This changed the ownership statement in
  [the design guide](../design.md#operation-and-transaction-ownership) and parts of
  [0010](0010-durable-inbox-local-processing.md) and
  [0018](0018-serialized-inbox-failure-recovery.md), which the contract moves edited.
- Two more records were edited in place by the steps that changed their subject. With command
  receipts, [0023](0023-logical-command-receipts.md) names the three receipt stores and their
  insert on the caller's transaction, and [0047](0047-shared-staged-participation.md) no longer
  lists `ReceiptScope`. The contract moves removed from 0047's participants `OutboxEnqueueRegistry`,
  the outbox rows staged by `IOutbox.Enqueue` and their verification, and the outgoing rows of
  due intents, contributions and workflows. Due intents, contributions, recurrence, Workflows and
  audit stay in staged participation; event-sourcing maintenance had already left it, because its
  rebuild saves its own repair.
- The SQL Server claim needs an index in the claim's `ORDER BY` order. In the first prototype
  run the index did not match and the spread was [0, 0, 198, 2] over 2503 ms; with a matching
  index it was even. The likely cause, not confirmed with a captured plan, is that with a sort
  in the plan `UPDLOCK` locks every row read and `READPAST` makes other workers see no work.
  The published DDL keeps the order, and reordering its keys fails the shared concurrent-dispatch
  proof.
- SQL Server keys compare under a binary collation, but `=` ignores trailing spaces, and the
  key columns are `nvarchar(200)`. Handler errors that end the whole transaction (a deadlock,
  `XACT_ABORT`) leave no savepoint, so the processing step cannot charge them. Intake's
  `HOLDLOCK` key-range locks last until the caller's transaction ends, so two transactions that
  each take intakes of distinct identities in crossing key gaps, or that hold other locks, can
  deadlock, and SQL Server ends one with error 1205; on PostgreSQL such intakes never wait. The
  alternative, a plain insert that recognizes the unique violation (`Number` 2627 or 2601),
  would need a `SqlServerErrors` classifier under rule 4; the package keeps the locking check and
  leaves 1205 to the caller's retry policy. The
  [SQL Server package](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql)
  lists these differences.

**Umbrine** uses `ConfigurePostgresOutbox`, `ValidateOutboxChanges` in both save overrides, `new
EfOutbox<AccessDbContext>(db).Enqueue(...)`, `AddPostgresOutboxDispatcher`,
`AddOutboxFailurePolicy` and `AddOutboxWorker` (`AccessDbContext.cs:35,45,57`,
`OrganizationInvitations.cs:93`, `AccessRegistration.cs:144-150`, `Umbrine.Worker/Program.cs:18`).
It changes package references and `using`s, makes the enqueue asynchronous on its transaction and
drops the validator with the contract moves. With PostgreSQL storage it drops the outbox mapping
and writes a migration that keeps the existing table when the model stops mapping it. It also
makes these changes:

- `AddOutboxWorker<AccessDbContext>` (`Program.cs:18`) gains the connection delegate, using the
  EF adapter's body for `AccessDbContext`.
- With PostgreSQL storage, `AddPostgresOutboxDispatcher<AccessDbContext, InvitationEmailPublisher>`
  (`AccessRegistration.cs:144-146`) becomes the `Gloaming.Messaging.Postgres` registration and
  names the outbox table identity, which the EF model then no longer supplies.
- The dispatcher returns `FailureRecorded` for an accounted publication failure. The
  integration tests that expect an exception for a withheld or failed delivery
  (`InvitationDeliveryTests.cs:179-185,225,260`, `InvitationTests.cs:646-650`) assert that
  result instead. The privacy assertions on the exception message
  (`InvitationDeliveryTests.cs:182-184`) move to the exception the dispatcher logs for the
  attempt through a registered logger, because none is thrown and the stored row keeps only the
  failure code. Every `DispatchNextAsync` call in the tests passes an open connection
  (`FoundationFixture.cs:392-393`, `InvitationDeliveryTests.cs:136-268`,
  `InvitationTests.cs:649`).

## Downstream cards

**Contract moves (X1, X3).** In effect on `main`. The nine interfaces moved into
`Gloaming.Messaging` unconstrained, with their result enums, `InboxDelivery`, the EF-free option,
failure, dead-letter and exception types, and the continuation contracts. `IOutbox`, `IInbox`,
`IInboxProcessor`, `IInboxHandler`, `IOutboxDispatcher` and both dead-letter readers take the
caller's transaction or open connection as this record states, with `FailureRecorded` for
accounted failures (decision B3 for the dispatcher). `EfOutbox`, the registry, the save
validators and their capability registrations are deleted, and `IOutbox` is implemented by
`PostgresOutbox<TDbContext>`, an insert on the given transaction that still reads its table from
the context's model. Hosting is renamed
`Gloaming.Messaging.Hosting`, without an EF reference, with its delegate-based workers and the
three registration helpers. Workflows, due intents and contribution sets enqueue with
`EnqueueAsync` on the context's transaction and no longer track outbox rows. The design guide,
the Messaging READMEs and 0009, 0010, 0018, 0019 and 0047 describe this: 0047 no longer lists
`OutboxEnqueueRegistry`, the `IOutbox.Enqueue` staging and its verification, or the outbox rows
of due intents, contributions and workflows among its participants. This step kept the EF
mapping of the Messaging tables, `OutboxMessageRecord`, `InboxMessageRecord`, `ConfigureOutbox`
and `ConfigureInbox`; PostgreSQL storage removes them with their replacements.

**PostgreSQL storage with the non-EF path.** `Gloaming.Messaging.Postgres` implements outbox,
dispatch, inbox, processing, dead letters, retention, diagnostics and schema DDL without EF.
It does not classify driver errors to make storage decisions: inbox deduplication uses
`ON CONFLICT` and reads the retained row. The package follows the ADO.NET convention for SQL it
issues; due intents, contributions and recurrence still use EF for their mapped state.
The asynchronous stores take explicit table identities. Dead-letter reads use SQL with the
same cursor scope and ordering, under the caller's database visibility rather than EF query
filters. The sample migrations create inboxes and outboxes with consumer-owned DDL. A shared
behaviour suite runs with caller-owned Npgsql transactions and with EF-begun transactions,
including concurrent dispatch, stale lease outcomes and conflicting intake. Backlog diagnostics
observe the caller's statement visibility, including uncommitted writes in that transaction.
Retention returns provisional counts; only the caller's commit makes deletion durable.
For dispatch with an RLS lane, the EF adapter opens the closed context connection through EF:
the lane checks the login before dispatch can claim work, and the adapter refuses an
already-open context connection. The dispatcher begins its own transactions and executes its
commands through ADO.NET, so EF transaction and command interceptors do not run for those
operations. Database grants and RLS policies still apply. See the
[PostgreSQL package contract](../../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md).

**SQL Server.** In effect on `main`. `Gloaming.Messaging.SqlServer` implements the same stores
as the PostgreSQL package on the base ADO.NET types, with no driver reference:
`UPDLOCK, READPAST, ROWLOCK` claims and processing steps, `OUTPUT`, `SYSDATETIMEOFFSET()` and
bracket quoting. Intake checks for the identity `WITH (UPDLOCK, HOLDLOCK)` before inserting, so
a concurrent intake waits instead of raising a unique violation, and there is no
`SqlServerErrors`; the cost is that intakes of distinct identities can deadlock (Consequences).
Dead-letter paging shares `DeadLetterPageRequest` with the PostgreSQL package
and spells out the keyset predicate. The shared behaviour suite runs with plain SqlClient
transactions and through an EF context, with `READ_COMMITTED_SNAPSHOT` both on and off, and
proves that four workers share a backlog through the index in `ORDER BY` order. The suite is a
Library project with one container. See the
[SQL Server package contract](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md).

**SQLite.** In effect on `main`: `Gloaming.Messaging.Sqlite` on Microsoft.Data.Sqlite with
`STRICT` tables, lowercase TEXT ids, integer-millisecond times and a first-statement write lock
in the processing step; the
[package README](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits)
documents the limits above. The shared storage behaviour suite runs on SQLite through the plain
driver, with deferred and with `IMMEDIATE` caller transactions, and through an EF context, which
also runs the Messaging EF adapter there. The harness declares one writer, so the suite skips
its three cases that need two open writers (dispatch beside an open producer, racing intakes and
racing processing steps) and doesn't require concurrent dispatchers to share the backlog; no
other case is excluded. Mutations of the write lock, the lease fences and the intake comparison
each turn a proof red (`SingleWriterTests`, the shared lease cases and `SqliteStatementTests`).
Two departures from the brief:
there is no `SqliteErrors`, because no storage decision classifies a driver error (intake uses
`ON CONFLICT DO NOTHING`, and a `SQLITE_BUSY` propagates to the caller); and keys or codes with
an unpaired UTF-16 surrogate are refused, because Microsoft.Data.Sqlite would store them as
U+FFFD.
Dead-letter paging and the shared input rules use `DeadLetterPageRequest` and
`MessagingStorageRules`, as on the other two databases.

**Provider-neutral EF suites.** In effect on `main` for `Gloaming.EntityFrameworkCore`,
Persistence ownership filtering, Auditing, Agents with Agents.Workflows, Conversations,
EventReactions and EventSourcing: each runs one shared suite on all three databases
([database support](../compatibility.md#database-support)). Provider knowledge stays only where
a database needs it: the audit stored-time check accepts Npgsql's microsecond timestamps under
Npgsql alone and compares exactly elsewhere, the natively-ended-transaction probe
(`ParticipationTransaction.cs`) is proven per driver, and SQLite's untranslated `DateTimeOffset`
ranges and ordering are a documented SQLite limit. PostgreSQL and SQLite suites are Fast; SQL
Server suites are Library. The Messaging EF adapter runs on all three databases.

**Messaging.Workflows.** In effect on `main`. One workflow behaviour suite
(`Messaging.WorkflowBehaviour`) runs on PostgreSQL, SQL Server and SQLite with each database's
Messaging storage package; the definition, registration and mapping cases need no database and
stay in the PostgreSQL project. Two library changes made that possible: `ConfigureWorkflows`
maps input and state through a package-owned JSON text converter that reads to 64 levels,
because of the three providers only Npgsql maps `JsonElement`; and the runner compares a loaded
process's type and tenant ordinally, because SQL Server's equality matched keys that differ in
case (under its default collation) or in trailing spaces. Types that differ only that way still
share a primary key on SQL Server, and
SQLite's single writer keeps competing turns from reaching the concurrency check; the
[package README](../../src/Gloaming.Messaging/Gloaming.Messaging.Workflows.EntityFrameworkCore/README.md#databases)
states both.

**Command receipts.** In effect on `main`; [0023](0023-logical-command-receipts.md) describes
the result. The step's brief was: create `Gloaming.CommandReceipts` and its `.Postgres`,
`.SqlServer` and `.Sqlite` packages with no EF reference, replacing
`Gloaming.CommandReceipts.EntityFrameworkCore.Postgres`. Acquire takes the caller's
transaction and serializes with the lock above; retain inserts on that transaction. Remove the
staged participation and receipts' save validation. Prove exactly one execution under
concurrent attempts on each database in one behaviour suite, with a lock-removal mutation per
database. Edit 0023 in place to name the new packages and the caller-transaction insert, and
remove `ReceiptScope` and the receipts adoption step from 0047's participants.

**ADO.NET pass over RLS and the feed.** In effect on `main`, as the convention above describes:
`Gloaming.Persistence.EntityFrameworkCore.Postgres` and the EventSourcing feed each have one
command helper, the driver's timeout and one quoting function, and neither classifies errors.
RLS policy deployment and the feed's own commands stopped taking EF's command timeout, which
changes behaviour for a consumer who sets only EF's timeout; a projection's EF output save keeps
EF's timeout. EF's command interceptors and logging no longer see the policy DDL.
`NpgsqlCommand` and `NpgsqlDbType` stay.
