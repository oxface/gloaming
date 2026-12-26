# 0050: Messaging storage seam

Date: 2026-12-15. Status: Implemented.

## Context

Gloaming supports SQL Server and SQLite beside PostgreSQL, and data access without EF, mostly
Dapper. That is two axes: data access (EF, ADO.NET) and database (PostgreSQL, SQL Server,
SQLite). Six package sets must not follow from it, and each database package must stay a
standalone utility: a consumer never calls, implements or registers a storage step.

Before this decision Messaging was EF-shaped in ways that only partly needed EF. The contracts
sat in the EF package, and nine interfaces used EF only for `where TDbContext : DbContext`, the
type parameter that names a module's store; Hosting referenced EF only for that constraint.
Dispatch, intake and processing were already base `DbCommand`s on the context's connection and
transaction, with the table name quoted through EF's `ISqlGenerationHelper`. The dead-letter
reads were EF LINQ, which is why they respected consumer query filters. The produce side staged
tracked rows: a synchronous `IOutbox.Enqueue` added a row for the caller's later `SaveChanges`,
a process-wide weak table remembered each row's message and transaction, and a save guard
checked the row before the save. Workflows, due intents, contribution sets and command receipts
staged their rows the same way.

The [library test](../conventions/library-design.md) applies: the consumer can call each
operation with its own connection and transaction without registering anything, it runs only
when invoked or installed, each guard protects against something outside the consumer's
control, and schema stays the consumer's artefact.
[0049](0049-package-boundaries-without-friend-access.md) applies too: shared code is public API
in the lowest owning package, never a copy.

## Decision

### Produce side: one contract that writes on the caller's transaction

Enqueue inserts the row at once, on a transaction the caller passes in:

```csharp
Task EnqueueAsync(DbTransaction transaction, OutgoingMessage message, CancellationToken cancellationToken = default);
```

The same contract serves EF and non-EF callers. A Dapper caller passes its own transaction. An
EF caller begins its transaction through the context and passes `GetDbTransaction()`; the
message commits with the saved business row and rolls back with it. No change tracker, registry
or save guard is involved.

Two other contracts were rejected:

- **Only the synchronous EF `Enqueue` that stages a tracked row.** It needs the outbox mapped in
  the EF model with each database's column types and defaults, so it needs EF-referencing
  packages per database (the six package sets). It also keeps the registry and save guard,
  which exist only to check the consumer's own tracked rows, and it gives a Dapper caller
  nothing.
- **Both: the staging `Enqueue` for EF callers beside `EnqueueAsync` for the others.** This
  keeps everything the first option needs and adds a second write path with its own proofs.
  The two produce the same row by different routes, which is a parallel rule for one input.
  The staging path would also be the only reason the outbox table stays in EF models, and an EF
  caller already commits and rolls back with `EnqueueAsync` on `GetDbTransaction()`, so it
  would buy EF callers only a synchronous call and one fewer round trip.

What it costs EF callers: enqueue is asynchronous, the insert is one more round trip instead of
joining the `SaveChanges` batch, and the message is written before the business save. A caller
that catches a failed `SaveChanges` and commits anyway commits the message; the contract states
that the caller commits only when every write in the transaction succeeded. Command receipts'
`RetainAsync` follows the same rule: it inserts on the caller's transaction.

Registration is optional and lives in each database package. A store is a plain object bound to
a table identity (`new PostgresOutbox<TStore>(table)`), stateless, and usable without any
registration; a helper such as `AddPostgresOutbox<TStore>(table)` only binds it under its key and
records the table there for [storage verification](0052-storage-verification.md).

### Transactions and connections come from the caller

- **Operations that fit in one transaction take the caller's `DbTransaction`** and use its
  connection: enqueue, inbox intake, one inbox processing step, the dead-letter readers'
  `GetAsync`, `ListAsync` and `RedriveAsync`, receipt acquire and retain, retention batches, the
  outbox backlog read, and the due-intent, contribution-set, recurrence and workflow operations,
  reads included. The caller commits.
- **The outbox dispatcher needs several transactions** (claim, then completion or accounting).
  It takes an open `DbConnection` with no transaction on it, never opens, closes or disposes it,
  and begins its transactions on it with ADO.NET. It refuses a connection that has a transaction,
  also one begun as SQL text. Npgsql and Microsoft.Data.Sqlite refuse such a begin themselves.
  SqlClient notices only a transaction begun through its API, so the SQL Server dispatcher asks the
  server for `@@TRANCOUNT` before each of its transactions.
- **The verification of a table** takes an open `DbConnection` with no transaction on it, and begins
  and rolls back its own ([0052](0052-storage-verification.md)).
- **The inbox processing step runs in the caller's transaction.** It locks one delivery, sets a
  savepoint, calls the handler, then either marks it processed and releases the savepoint or
  rolls back to the savepoint and records the failure, and returns `Processed`,
  `FailureRecorded` or `NoWork`. A storage package that began the transaction with ADO.NET would
  force an EF handler to adopt it with `UseTransaction`. On a `UseRls` context whose model
  selects RLS tables, adoption accepts only an open transaction that a selected context in the
  operation scope began through EF and initialized for its setting and tenant; a transaction
  begun with ADO.NET has no such owner, so the RLS interceptor refuses it.
  With the caller's transaction, an EF handler uses its context as it is. The handler receives
  the message and the transaction (`InboxDelivery`): a Dapper handler writes on the
  transaction; an EF handler uses the context that began it.

The dispatcher commits its own transactions, so its results are durable outcomes: an accounted
publication failure returns `FailureRecorded` once it commits under the fence. The processing
step's results are provisional: `Processed` and `FailureRecorded` describe writes in the
caller's transaction, which only the caller's commit makes durable; after a rollback neither the
processed mark nor the failure count persists. For both, an exception means the outcome is
unknown, and the Hosting workers' fault handling follows that contract.

**The dispatcher's transactions skip EF's transaction interceptors.**
`OpenDispatchConnectionAsync` requires the context's connection to be closed and
opens it through the context, so EF's connection interceptors run before the dispatcher
receives the connection. The dispatcher then begins its own transactions on it with ADO.NET, so
EF's transaction interceptors don't run for them, and its ADO.NET commands never reach EF's
command interceptors. Enqueue, intake and the processing step keep the transaction hooks,
because they run on a transaction the caller began through the context. The Hosting worker
resolves a fresh scope, and so opens a connection, per dispatch call. Skipping the transaction
hooks is acceptable for these reasons:

- Skipping EF's transaction hooks also skips tenant setup: the dispatcher gets a tenant setting
  only from the open. On a `UseRls` context whose model selects RLS tables, the tenant
  interceptor writes the operation's tenant when EF begins a transaction, and at the open only
  under `RlsScope.TransactionOrConnection`. Under the default `RlsScope.Transaction` a
  dispatcher on such a context therefore runs with an empty setting whether or not the
  operation has a tenant: tenant policies on the outbox table hide every row, and each call
  returns `NoWork` without an error. Under `RlsScope.TransactionOrConnection` a tenantless open
  fails with `TenantRequiredException` before the dispatcher receives the connection, and an
  open with a tenant dispatches only that tenant's rows. Dispatch on a row-security lane, or on
  a context without `UseRls` whose login the outbox policies authorize for its intended rows:
  the database enforces installed RLS policies under the caller's login, without EF's
  transaction setup.
  [`RlsContextDispatchTests`](../../tests/ContextComposition.Tests/RlsContextDispatchTests.cs)
  pins both scopes.
- Gloaming installs nothing on a row-security lane, so the lane loses nothing: the exempt policy
  authorizes the lane login's rows whichever API begins the transaction, and
  `TenantRls.VerifyLaneAsync` checks that login at deployment
  ([0041](0041-postgres-tenant-row-security-scope.md)).

Two shapes that would run EF's transaction hooks were rejected:

- **A consumer delegate that begins each dispatcher transaction through the context.** EF's
  wrapper stays current after its native transaction ends, so the delegate would also have to
  return the EF wrapper and the dispatcher would have to dispose it.
- **A callback after each ADO.NET begin.** Tenant setup is internal to the RLS interceptor, so
  the callback would need it as new public RLS API.

Both add surface so that the default `RlsScope.Transaction` reaches the dispatcher, where
connection scope already sets the tenant at the open.

### Shared sequences, and no provider interface

A database package owns its SQL and is usable alone. No storage step is publicly callable, no
consumer implements or registers one, and there is no cross-database SQL-dialect layer. A
sequence that is the same on every database lives once, in the lowest neutral package, as an
abstract base class whose protected steps Gloaming's database packages implement.
[0051](0051-persistence-model.md) says which capabilities have a database package.

For Messaging, the outbox dispatch sequence and the inbox processing sequence live in
`Gloaming.Messaging` as two abstract bases, `OutboxDispatcher<TStore>` and
`InboxProcessor<TStore>`: the base holds
the control flow, the failure decisions, instrumentation, logging and exception wrapping, and
each step is one database's statements, for example claiming one row, completing it, or
recording its failure. Each database
package's dispatcher and processor stays a sealed public class with its own constructor and
registration, so the consumer constructs and registers the same types; only the steps are
protected. The receipt sequence (lock, read, compare; retain) lives in
`Gloaming.CommandReceipts` the same way. A workflow's turn lives in `Gloaming.Messaging`, in
`Workflow<TStore, TStart, TState>`: the base matches replies, runs the definition and keeps the
ledger of requests, and each database's sealed workflow store supplies the protected steps that
refuse a transaction a turn can't run on, read and lock the row, wait for an open start that the
read could not see, insert the row if absent and update it if the version matches
([0014](0014-bounded-durable-continuations.md)). One more step does nothing by default;
PostgreSQL's store uses it to set a [guard](#the-save-guard-without-ef) just before the workflow's
method. Enqueue, intake, retention, diagnostics and DDL each issue one statement or use a mechanism
that differs per database, so each database package keeps its own. The dead-letter readers and the
registration helpers are mostly identical too, but what they share is statement text, row mapping
and the type they construct, not a sequence of steps; they stay per database for now. The rules all
of these share are public API in `Gloaming.Messaging`, listed below.

A provider interface here is a supported public interface, delegate or step through which a
caller drives a database package's storage steps or a consumer supplies its own. None exists.
The role interfaces are operations the consumer calls whole; a database package implements
them, and the consumer chooses and registers that implementation. The only Gloaming callers of
a role are the optional parts the consumer installs: the Hosting workers call
`IOutboxDispatcher` and `IInboxProcessor`, Workflows and contribution sets call `IOutbox`, and
contribution sets and recurrence call `IDueIntents`, the way the dispatcher calls the consumer's
`IMessagePublisher`. The connection and transaction sources a Hosting worker
resolves are registered by the consumer, which may use the EF adapter's implementations for a
context; they supply no storage step, and the EF adapter calls neither Hosting nor a database
package.

Protected members are visible to any assembly that derives from a base, so nothing stops a
third party from deriving a dispatcher for its own database: the bases are a provider seam in
fact. They are not a supported extension point. Their documentation must say so, and their step
signatures may change in any release. Unlike the `.Internal` API that
[0049](0049-package-boundaries-without-friend-access.md) rejects, a change to a step is a
public, versioned change to a shipped type, recorded as breaking like any other; what the bases
withhold is a promise of stability to third-party derivations. Gloaming's own database packages
change with a base in the same release.

Rejected:

- **Public step interfaces**, one per capability, that a neutral sealed class calls, such as
  an `IRlsDialect` that would carry each database's row-security setup statements and
  verifier. They need the same step-level seam as the bases, so they save no code, but every
  step becomes a public operation: a caller could claim a row without completing it or record a
  failure for a claim it doesn't hold, so each step would need its own guards, documentation
  and proofs, against the consumer's own calls. A consumer could also implement and register a
  step, which makes it a persistence-provider layer that Gloaming would then support. And the
  consumer's constructors and registrations would change, or a wrapper class per database and
  role would remain.
- **A copy of each sequence in each database package.** It breaks
  [0049](0049-package-boundaries-without-friend-access.md)'s rule against copies: every change
  to cancellation, the publication deadline, failure accounting or logging is made in each
  package, and only the shared behaviour suite, run on each database, detects drift. The
  measurement below shows how much is copied.
- **A sequencing helper that takes each storage step as a delegate.** It is a public step
  interface in another form.
- **A cross-database SQL-dialect object** (quoting, lock hints, clock, row limits) that
  neutral code composes statements from. The databases differ in steps, not only in strings:
  PostgreSQL and SQL Server lock the row with a separate statement before the fenced
  completion, while SQLite completes in one statement under the database write lock;
  PostgreSQL intake repeats insert and compare up to three times, while SQL Server intake takes
  a key-range lock and compares the retained envelope in .NET.

Row security stays PostgreSQL-only for now. A port follows this rule, but its steps would serve
both the tenant interceptor and policy deployment and verification, which one base cannot serve,
so that port settles its own shape.

### The store key and the contracts in `Gloaming.Messaging`

The key is an unconstrained type parameter, `TStore`. It names one registration: table identity,
options, policy. Gloaming never resolves it to a context. EF consumers use their context type by
convention (`IOutboxFailurePolicy<AppDbContext>`); others use any marker type.

`Gloaming.Messaging` holds:

- the role interfaces, unconstrained, with the result enums declared beside them: nine for the
  outbox and inbox, `IDueIntents<TStore>` and `IContributionSets<TStore>`. All but
  the two failure policies take the transaction or connection as above;
- the EF-free types they use: `InboxDelivery`, both options types, the failure decisions and
  failures, the dead-letter records, pages and queries, the two accounting exceptions,
  `OutboxCompletionException`, `OutboxBacklogSnapshot` and `MessagingFailureCodes`;
- `StorageTable`, the validated schema and table identity;
- the abstract `OutboxDispatcher<TStore>` and `InboxProcessor<TStore>` bases that hold the
  shared sequences, and the types their steps exchange: `RetainedOutgoing` and
  `RetainedIncoming` (a claimed or locked row's stored values, the envelope as text, which the
  base rebuilds through current admission) and `AccountedFailure`. The attempt
  instrumentation and the normalization of failure decisions are internal to
  `Gloaming.Messaging`, used only by the bases;
- the abstract `DueIntents<TStore>` ([0024](0024-finite-due-intent-handoff.md)) and
  `ContributionSets<TStore>` ([0027](0027-technical-contribution-completion.md)) bases, their keys,
  definitions and results, and `RetainedContributionSet` and `RetainedContribution`, which carry
  stored rows between a step and its base;
- the abstract `RecurringIntents<TStore>` base ([0025](0025-bounded-recurring-intents.md)) with
  `RetainedRecurringIntent`, `IRecurrenceCalendar`, `IntervalRecurrenceCalendar` and the keys,
  policies and results of recurrence;
- the shared rules that never call back into storage: `MessagingFailureRules` validates
  failure codes and retry delays, which the bases apply to every decision;
  `DeadLetterPageRequest` admits a dead-letter page query and encodes its continuation, while
  each database package keeps the paging SQL; `MessagingStorageRules` admits dispatcher and
  processor options, which the bases and each registration apply, and retention batch sizes;
- the workflow contract `IWorkflow<TStart, TState>`, which takes the caller's transaction as above
  and no store key, its definition types, and the abstract `Workflow<TStore, TStart, TState>` base
  ([0014](0014-bounded-durable-continuations.md)) with `RetainedWorkflow`, which carries a stored
  row between a step and its base.

Every write to a Messaging table, the workflow table included, is SQL sent at once, so Gloaming
stages no row of them and has no enqueue registry, save guard or save capability for them. The
library ships no EF entity type for the Messaging tables, and a model configuration only as an
optional mapping for migrations, which no storage package references: the stores use the
table identity, read dead letters and workflow rows with SQL and provide DDL text for
consumer-owned migrations. Consumer models may map their own read views or policy metadata; storage
never consults them.

**Hosting is EF-free.** The `Gloaming.Messaging.Hosting` workers resolve the role and a
consumer-registered source in a fresh scope: an `IOutboxConnectionSource<TStore>` yields the open
connection (outbox), and an `IInboxTransactionSource<TStore>` begins an `IInboxTransaction`
(inbox), which the worker commits after one step and disposes. The worker, not a consumer
callback, sequences begin, step, commit and dispose, and runs neither the step nor the commit
twice. The commit goes through the source's object, so a context-backed source commits through
EF and its transaction interceptors still run. The sources use BCL types only and live in
`Gloaming.Messaging`, so the EF adapter implements them without referencing Hosting. The step
takes its handler as an argument; the worker resolves the subscription's keyed handler from DI.
The EF adapter's two sources take a context whose connection is closed and refuse an open one. The
inbox source does so because an open one can hold a transaction begun as SQL text, which EF doesn't
know of. The outbox source does so that EF opens the connection and its connection interceptors run
before the dispatcher uses it.
The registration helpers `AddOutboxFailurePolicy`, `AddInboxFailurePolicy` and `AddInboxHandler`
live in `Gloaming.Messaging` beside the roles they key on, so a module that owns a handler or
policy references no worker package. They cost no package dependency: the dependency injection
abstractions are part of the .NET 11 shared framework.

### Packages: one storage package per database, one thin EF adapter

| Package | References | Contents |
| --- | --- | --- |
| `Gloaming.Messaging` | `Gloaming.Json` | Envelopes, publisher, instrumentation, the contracts, rules and sequence bases above, and the three registration helpers. |
| [`Gloaming.Messaging.Postgres`](../../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md) | `Gloaming.Messaging`, `Gloaming.StorageVerification.Postgres`, Npgsql | Outbox, dispatcher, inbox, processing step, dead letters, retention, diagnostics, due intents, contribution sets, recurrence, workflows, DDL text and the verification of each table. |
| [`Gloaming.Messaging.Cronos`](../../src/Gloaming.Messaging/Gloaming.Messaging.Cronos/README.md) | `Gloaming.Messaging`, Cronos | The cron calendar for recurrence. |
| [`Gloaming.Messaging.SqlServer`](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md) | `Gloaming.Messaging`, `Gloaming.StorageVerification.SqlServer` | The same for SQL Server, without due intents, contribution sets and recurrence, on the base ADO.NET types: the caller's SqlClient connection supplies the driver. |
| [`Gloaming.Messaging.Sqlite`](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md) | `Gloaming.Messaging`, `Gloaming.StorageVerification.Sqlite` | Everything the PostgreSQL package has, for SQLite, on the base ADO.NET types. |
| [`Gloaming.Messaging.EntityFrameworkCore`](../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore/README.md) | `Gloaming.Messaging`, `Gloaming.EntityFrameworkCore`, EF Core Relational | The thin adapter: the context's native transaction (requiring an explicit EF transaction), opening its closed connection through EF for the dispatcher, an EF inbox handler base that checks the delivery's transaction is the context's and saves, and the connection and transaction sources the Hosting workers resolve. It references no database package. |
| [`Gloaming.Messaging.Hosting`](../../src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md) | `Gloaming.Messaging`, hosting and DI abstractions | The workers. |
| [`Gloaming.Messaging.EntityFrameworkCore.Postgres`](../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md) | `Gloaming.Messaging`, EF Core Relational | An optional mapping of the PostgreSQL tables, for EF migrations only. |
| [`Gloaming.Messaging.EntityFrameworkCore.SqlServer`](../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.SqlServer/README.md) | `Gloaming.Messaging`, EF Core's SQL Server provider | The same for the SQL Server outbox, inbox and workflow tables. The provider, because only it describes clustered indexes, nonclustered keys and included columns. |
| [`Gloaming.Messaging.EntityFrameworkCore.Sqlite`](../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md) | `Gloaming.Messaging`, `Gloaming.EntityFrameworkCore.Sqlite`, EF Core Relational | The same for SQLite. `UseSqliteStrictTables()` is in [`Gloaming.EntityFrameworkCore.Sqlite`](../../src/Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md), which references EF Core's SQLite provider without the native library, because the SQL generator that writes `STRICT` derives from its generator. |

The storage packages reference no EF package, `Gloaming.Messaging` and Hosting name no EF package
or driver, and no package depends on Dapper: a Dapper caller uses its own extension methods on
the same connection. `tests/Architecture.Tests/PackageDependencyTests.cs` enforces these rules.

The three mappings have no row class and no `DbSet`, the stores don't use them and no other package
references them. The DDL text stays the reference: a table that a mapping creates passes the same
verification as one created from the text.

Workflows take the consumer's `IOutbox<TStore>` and recurrence its `IDueIntents<TStore>`; both call
it on the transaction their caller passes. Each of the three storage packages stores workflows.

The copies, measured at `1c5aa006` before the bases: the dispatcher and processor files hold
669 non-blank lines on PostgreSQL, 690 on SQL Server and 660 on SQLite. Of these, 619 SQL
Server lines (90%) and 569 SQLite lines (86%) match a PostgreSQL line, and 552 lines are the
same in all three, 358 of them neither comments nor punctuation alone. Across the three
Messaging storage packages, 1,622 of SQL Server's 2,017 non-blank lines (80%) and 1,489 of
SQLite's 1,952 (76%) match PostgreSQL's 1,918, and 1,414 are the same in all three, 896 of them
neither comments nor punctuation alone. What differs is each step's statements, parameter
binding and row mapping, and the isolation each database begins with; the control flow around
them is the same. With the bases, measured the same way, the dispatcher and processor files
hold 315 non-blank lines on PostgreSQL and 335 on SQL Server and SQLite; the 138 code lines
still the same in all three are usings, step signatures, constructors, parameter binding, row
mapping and the statement text each database owns. The counts come from a prefix-normalized GNU `diff` (its longest common
subsequence, so a line counts once and in order), run in bash from the repository root; `code`
counts lines that are neither comments nor punctuation alone:

```bash
(cd src/Gloaming.Messaging
# One package's files in role order: provider names replaced, indentation and blank lines dropped.
n() { p=$1; shift; (cd Gloaming.Messaging.$p && ls $@ | sed "s/^$p//" | sort |
  while read -r f; do cat "$p$f" 2>/dev/null || cat "$f"; done) |
  sed -E 's/Postgres|SqlServer|Sqlite/Db/g; s/^[[:space:]]+//' | grep -v '^$'; }
same() { diff --unchanged-line-format=%L --old-line-format= --new-line-format= "$1" "$2"; }
for f in '*OutboxDispatcher.cs *InboxProcessor.cs' '*.cs'; do
  all=$(same <(same <(n Postgres $f) <(n SqlServer $f)) <(n Sqlite $f))
  echo "$f: lines $(n Postgres $f | wc -l) $(n SqlServer $f | wc -l) $(n Sqlite $f | wc -l);" \
    "same as PostgreSQL $(same <(n Postgres $f) <(n SqlServer $f) | wc -l)" \
    "$(same <(n Postgres $f) <(n Sqlite $f) | wc -l); in all three $(wc -l <<<"$all")," \
    "code $(grep -v '^//' <<<"$all" | grep -c '[[:alpha:]]')"
done)
```

**Schema.** Each database package publishes its DDL as SQL text for a table identity. The consumer
puts the literal SQL into a migration it owns: `migrationBuilder.Sql(...)` for EF, or a DbUp or
plain SQL script. An EF application can instead map the tables with the optional package above and
let its migrations create them. The function exists to generate the text, not to run at startup. A
`Verify…TableAsync` method beside it compares a live table with the text, on a temporary table that
it rolls back ([0052](0052-storage-verification.md)).

### The save guard without EF

A non-EF store gets no save guard and needs none: writes happen on the caller's transaction
immediately, so no staged row waits for a later save. What remains guards against things
outside the consumer's control:

- table constraints in the published DDL;
- the dispatcher's lease fence against concurrent workers and crashes: a late completion after
  reclaim returns `ClaimLost`;
- the driver's refusal of an ended transaction. After commit, Npgsql keeps
  `DbTransaction.Connection` and refuses the command ("Transaction is already completed");
  SqlClient and Microsoft.Data.Sqlite clear it, which the storage package's null check rejects.
  Npgsql refuses only until another transaction begins on the connection, and Microsoft.Data.Sqlite
  does not learn of a `COMMIT` sent as SQL text. The inbox processing step therefore also releases
  its savepoint after the completion, which fails when the handler's end of the transaction took
  the savepoint with it. A workflow turn on PostgreSQL has the same guard: it sets a savepoint just
  before the workflow's method and releases it with its first write.

For EF consumers the save coordinator has no capability for Messaging, workflows included, and no
command receipt participation; it serves the capabilities that work on a context's
[tracked entities](../../src/Gloaming.EntityFrameworkCore/README.md).

### ADO.NET convention

Every package that issues raw SQL follows these rules:

1. **Base types.** Commands come from `DbConnection.CreateCommand()` with `DbParameter`s.
   Driver types appear only where the base API cannot express the need: error codes (rule 4),
   and PostgreSQL mechanisms such as RLS, where `NpgsqlCommand` and `NpgsqlDbType` are
   legitimate.
2. **One timeout rule.** Storage never sets `CommandTimeout`, so every command inherits its
   connection's default: the connection string's `Command Timeout` in Npgsql and SqlClient, and
   `SqliteConnection.DefaultTimeout` in Microsoft.Data.Sqlite, which starts as the connection
   string's `Default Timeout`. EF's SQLite provider writes its `CommandTimeout` option into that
   property on a connection that EF creates or that the consumer passes to `UseSqlite`, so there
   the option reaches storage commands too. A connection set with `SetDbConnection` keeps its own
   default. Commands that EF itself issues, such as a projection's output save, keep EF's
   timeout. On PostgreSQL and SQL Server, an EF consumer that sets EF's timeout sets the
   connection string too.
3. **One quoting rule per database**, applied to a validated table identity by every package on
   that database: `NpgsqlCommandBuilder.QuoteIdentifier` on PostgreSQL, brackets with `]`
   doubled on SQL Server, double quotes with `"` doubled on SQLite. Each SQL Server and SQLite
   package implements its rule in one non-public function (`SqlServerSql.Quote`,
   `SqlServerCommandReceipts.Quote`): Messaging references no driver, so it cannot call
   `SqlCommandBuilder.QuoteIdentifier`, and these packages share no SQL dialect code. Messaging
   storage doesn't use EF's `ISqlGenerationHelper`.
4. **One public error classifier per database package that classifies errors** (`PostgresErrors`,
   `SqlServerErrors`, `SqliteErrors`). `DbException.SqlState` identifies a unique violation only
   on Npgsql; it is null on SqlClient (`Number` 2627 or 2601) and Microsoft.Data.Sqlite (code 19,
   extended 1555 or 2067). The command-receipt stores and the Messaging storage packages never
   branch on a driver error code, so none of these classifiers exists. That is not blanket
   propagation: a database error goes through the operation's general failure path without its
   code being read. In the inbox step a failed completion statement is accounted like a handler
   failure; a failed accounting write surfaces as `InboxFailureAccountingException` or
   `OutboxFailureAccountingException`, and the dispatcher wraps a failed completion write in
   `OutboxCompletionException`. Elsewhere the driver's exception propagates. Inbox intake and a
   workflow start avoid the unique violation: `ON CONFLICT` on PostgreSQL and SQLite, then a
   comparison with the retained row; on SQL Server an `UPDLOCK, HOLDLOCK` existence check, whose
   key-range locks can deadlock (Consequences).
5. **No EF raw SQL** (`ExecuteSql…`, `FromSql…`, `SqlQuery…`) in storage that serves non-EF
   callers, command receipts and recurrence included.
6. **Database time from the database**: `clock_timestamp()` on PostgreSQL,
   `SYSDATETIMEOFFSET()` on SQL Server, and on SQLite the host clock as integer Unix
   milliseconds, which SQLite keeps constant within one statement step.
7. **Type mapping stays in the database package.** Microsoft.Data.Sqlite binds `Guid` as TEXT,
   so SQLite ids are lowercase TEXT in `STRICT` tables; a `BLOB` id column fails. JSON is text
   with `json_valid` on SQLite and `ISJSON` on SQL Server, and `jsonb` on PostgreSQL. The SQLite
   tables of Messaging and of command receipts also refuse an identifier in another form than the
   stores write, such as upper case, with a check, because the stores find a row by the text of its
   identifier and would miss such a row. `uuid` on PostgreSQL and `uniqueidentifier` on SQL Server
   compare the value, so those tables need no check. A stored identifier that Messaging or the event
   feed can't parse on SQLite is `InvalidDataException`.
8. **Isolation is the package's own rule**, checked on the base API where it matters. PostgreSQL
   and SQL Server require `ReadCommitted` for inbox intake, one inbox processing step, retention
   batches, the outbox backlog read, receipt acquire and workflow turns, and PostgreSQL also for
   due-intent suppression, release and retention, contribution add and timeout, and recurrence
   planning and stopping. The PostgreSQL feed's turns and activation require it too. SQLite takes
   the write lock with its first statement.

RLS (`Gloaming.Tenancy.EntityFrameworkCore.Postgres`) is a PostgreSQL mechanism by nature,
so it keeps `NpgsqlCommand` and binds `NpgsqlDbType` where a value needs it. It builds every
command it issues through one internal helper that sets no `CommandTimeout`
(`RlsCommands.Command`) and quotes through one function (`RlsCommands.Quote`). RLS policy
deployment (`TenantRls.ApplyAsync`) runs its DDL through that helper, not EF raw
SQL, so EF's command interceptors and logging don't see it. The `DbCommand` parameters in RLS
belong to EF command-interceptor overrides; the package constructs none.

The committed feed ([0028](0028-committed-feed-and-projection-generations.md)) follows the
convention like Messaging storage: one EF-free package per database,
`Gloaming.EventSourcing.Postgres` and `Gloaming.EventSourcing.Sqlite`, each building its commands
from `DbConnection.CreateCommand()` with `DbParameter`s through one internal helper that sets no
`CommandTimeout` (`PostgresFeedSql.Command`, `SqliteFeedSql.Command`) and quoting through one
function (`PostgresFeedSql.Quote`, which calls `NpgsqlCommandBuilder.QuoteIdentifier`, and
`SqliteFeedSql.Quote`). The PostgreSQL feed sets `DbType` on its text parameters and uses no
`NpgsqlDbType`. Apart from that quoting, driver types appear only in each package's check that the
caller's connection and transaction are its driver's (`NpgsqlConnection` and `NpgsqlTransaction`,
`SqliteConnection` and `SqliteTransaction`).
The feed's reads and checkpoint statements take the connection's default timeout (rule 2);
a projection's output save through `SaveChanges` in the EF projection runner and any EF work in
the consumer's reducer keep EF's.
Neither feed package classifies database errors.

### Provider test seam

One behaviour suite lives in a non-packable test-support library as abstract xUnit classes.
Each database has its own suite project, derives the classes and supplies a harness
(connections, DDL and that database's stores). No source file is linked; xUnit v3 discovers the
inherited facts in each deriving assembly.

Cost: the shared suite is written once, plus about 90 to 100 lines of harness per database.
PostgreSQL and SQLite suites are Fast projects (`.Tests`), with one PostgreSQL container and
none, and SQL Server suites are Library projects (`.IntegrationTests`), as the
[suite suffixes](../../tests/STRATEGY.md#suite-suffixes) require: each SQL Server suite starts one
SQL Server 2022 container, a 1.69 GB image (Microsoft requires 2 GB of memory for it).

The Messaging storage suite is split into classes by subject and runs in full on each database with
the plain driver. An EF context on each database, and the Dapper sample on PostgreSQL, run its
[`CallerBehaviour`](../../src/Gloaming.Messaging/tests/Behaviour/Storage/CallerBehaviour.cs): the
cases about the transaction the caller begins and ends, the connection it opens for dispatch and its
business writes. The stores take the caller's `DbTransaction` or `DbConnection` and don't know how it
was opened, so the other cases would run the same code again
([second runs](../../tests/STRATEGY.md#second-runs)). Through EF these cases also run the Messaging
EF adapter's dispatch connection on all three databases. One class more runs through EF, on
PostgreSQL and SQL Server:
[`OutboxCompetitionBehaviour`](../../src/Gloaming.Messaging/tests/Behaviour/Storage/OutboxCompetitionBehaviour.cs).
It reaches no further code of the adapter, but `CallerBehaviour` passes with an adapter that gives
several contexts one dispatch connection, because its dispatchers never use it at the same time. On
SQLite the plain driver's caller
transactions are deferred, so that each operation must take the write lock itself, and EF's are
`IMMEDIATE`. A storage proof never asks which database it runs on. What needs two open writers is in
two classes, for the outbox and the inbox, that only the PostgreSQL and SQL Server suites derive:
both with the plain driver, which SQL Server repeats with `READ_COMMITTED_SNAPSHOT` off, and the
outbox one through EF. SQLite's own suite proves what a second writer meets there; mutations of
SQLite's write lock, lease fences and intake comparison each turn a proof red. The command-receipt
suites, and the provider-neutral EF packages with an EF harness that supplies provider options, also
share one suite per family; some of their proofs still branch on the database ([database
support](../compatibility.md#database-support)). The workflow suite is shared too and, like the
storage suite, never asks which database it runs on.

### SQLite limits

Guaranteed, as on the other databases: enqueue is atomic with the caller's writes; each message
is published at least once and completed once under concurrent workers; the lease token fences
late completion after a reclaim; failures are counted and dead-lettered; a receipt key executes once.

Not guaranteed (the [package README](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits)
states them):

- **No parallel dispatch.** Every claim, completion and accounting step is a write transaction
  on one database lock, so workers serialize and can starve: with four workers one took all
  200 messages. One worker per database is the supported setup.
- **An inbox handler blocks every other writer** for as long as it runs, business writes
  included. The wait is bounded by the waiting connection's default timeout (rule 2), after
  which the writer fails with `SQLITE_BUSY`.
- **One host.** The database clock is the host clock, and file locking needs a local file
  system.
- **Any open default transaction holds the write lock.** Microsoft.Data.Sqlite's default
  `BeginTransaction()` begins `IMMEDIATE` (only `deferred: true`, or `ReadUncommitted`, defers
  it), and EF's SQLite provider begins through that call (read in the 10.0.16 sources). So a
  producer's or handler's open transaction blocks every other writer from `BEGIN` on, before
  it issues a statement.
- **The first-statement lock can still fail.** If a deferred caller has already read, the
  operation's first statement must upgrade that read transaction, and SQLite refuses with
  `SQLITE_BUSY` (`SQLITE_BUSY_SNAPSHOT`, extended code 517, once another connection has committed
  since the read began; waiting doesn't help, because only a new transaction gets a new snapshot,
  but the driver still retries until the default timeout). Without WAL the two transactions block
  each other until one times out. `SingleWriterTests` proves the operation fails closed: nothing is
  written and no message runs twice, and the caller retries in a new transaction.
- **Keys and codes with an unpaired UTF-16 surrogate are refused**, because
  Microsoft.Data.Sqlite would store them as U+FFFD and make two different keys equal.

The package takes the write lock with the first statement of every operation that reads before it
writes. In `Gloaming.Messaging.Sqlite` these are the inbox processing step, a workflow turn,
planning and stopping a recurrence, suppressing one due intent, adding a contribution and timing out
a set. Enqueue, intake, staging, registration, release, batch suppression, redrive and retention
write first, and the dispatcher begins its own transactions `IMMEDIATE`. Without that lock a
competing writer could commit while a handler runs in a deferred transaction, which
`SingleWriterTests` refuses. The consumer sets WAL journal mode; the DDL doesn't.

Storage stores clock times as integer milliseconds and a caller's due instant as integer
microseconds, and reads them with SQL. EF LINQ cannot order or compare `DateTimeOffset` on SQLite,
which is one more reason the dead-letter readers are SQL.

### Command receipts per database

- PostgreSQL: `pg_advisory_xact_lock` on a hash of the table identity and full key.
- SQL Server: `sp_getapplock` with `@LockMode = 'Exclusive'` and `@LockOwner = 'Transaction'`
  on a hashed resource name of the full key (the limit is 255 characters). Application locks
  belong to the database, and the name leaves out the table: SQL Server resolves a table name
  through the database collation and ignores trailing spaces, so a hash of the spelling would
  give one table several locks. Receipt tables in one database share the lock space.
- SQLite: the database write lock, taken by the first statement.

All three release with the caller's transaction. Acquire takes the caller's transaction and
serializes with the lock; retain inserts on that transaction. Receipts take no part in staged
participation and have no save guard.

Packages: `Gloaming.CommandReceipts` for the EF-free key, content and conflict types and the
store base, and `Gloaming.CommandReceipts.Postgres`, `.SqlServer` and `.Sqlite`, none of which
references EF. The optional mappings of the table for EF migrations are packages of their own, one
per database, which the stores don't use. The core package exists because the three database packages
share those types and the acquire and retain sequence ([0049](0049-package-boundaries-without-friend-access.md)).
The sequence lives there once, in the abstract `CommandReceiptStore`: it validates the input,
takes the lock, reads, compares and replays, or inserts the receipt. The read and insert
statements are the same on every database and live there too. Each database package supplies the
quoted table, its DDL, the lock (with the isolation check where the database needs one) and,
where needed, how a parameter value is bound, so it keeps its own lock and type mapping.
Each database package also references the `Gloaming.StorageVerification` package of its database, and
has a verification of its table and an optional registration, which records that table
([0052](0052-storage-verification.md)). The text rule for key text, comparison input and results is
internal to the core package: the base and the key and content types apply it.
[0023](0023-logical-command-receipts.md) owns the receipt contract; the
[package README](../../src/Gloaming.CommandReceipts/README.md) owns its setup.

### PostgreSQL workflow start lock

A workflow start on PostgreSQL also takes `pg_advisory_xact_lock`, inside its insert statement, on
`hashtextextended` of the table, the workflow type and the ID. A reply or signal takes the same lock
only when its locking read finds no row, and then reads once more. A start and a reply make the same
locking read, so the store cannot tell which of them found nothing; the base calls the waiting step
for a reply or signal only. The lock is not taken before every read, as receipts take theirs,
because the second of two equal starts would then wait before its method runs, and every turn would
pay for a lock that only a missing row needs. SQL Server and SQLite need no such lock.

The two locks hash differently. The receipts' key is a documented SHA-256 frame, computed by a
private function in a package that Messaging does not reference; sharing it would take a new public
member or dependency. PostgreSQL's own text hash needs neither, and an
[application's entity lock](../../modular-monolith-patterns/references/entity-work.md) uses it too. Under
either hash a collision only makes two transactions wait for each other.

### Scope

In scope: the provider-neutral EF packages, outbox, inbox, command receipts and
workflows on all three databases, and the non-EF path on all three: the storage
packages reference no EF on any database, the shared suite runs its non-EF cases on all three,
the PostgreSQL and SQLite package READMEs show a Dapper caller, and the SQL Server README shows
the same path with plain SqlClient and names Dapper for the business write. Only the compiled
and tested Dapper sample ([`samples/Dapper`](../../src/Gloaming.Messaging/samples/Dapper/Billing.cs))
is PostgreSQL-only.

Due intents, contribution sets and recurrence are in scope on PostgreSQL and SQLite, with and
without EF. SQLite is the second database that proves their contracts. SQL Server follows after
0.4.0. Row security stays PostgreSQL-only. The event feed follows
[0028](0028-committed-feed-and-projection-generations.md): an EF-free package on PostgreSQL and on
SQLite, and none on SQL Server.

### Evidence

A throwaway prototype, never merged
([`prototypes/storage-seam`](https://github.com/oxface/gloaming/tree/2ff490c992d5d32719fd3182ddbc3cfa724a580e/prototypes/storage-seam)),
implemented the outbox, inbox intake, one processing step and command receipts as EF-free
contracts, one storage project per database with one driver and no EF package, and an EF
project with no driver. One behaviour suite of 15 facts ran unchanged on all three databases,
each deriving it with a harness of 90 to 101 lines. It showed that the seam needs no provider
interface, and measured the costs and limits above:

| Behaviour | PostgreSQL | SQL Server | SQLite |
| --- | --- | --- | --- |
| Dapper caller, and EF caller on `GetDbTransaction()`: commit, then rollback | atomic | atomic | atomic |
| 4 workers, 200 messages | each once, 117 ms, spread [49, 50, 50, 51] | each once, 1129 ms, [50, 50, 49, 51] | each once, 1803 ms, [200, 0, 0, 0] |
| Publisher fails three times, policy dead-letters | 3 recorded, dead-lettered | same | same |
| Lease expires during publication | reclaim publishes, late completion `ClaimLost` | same | same |
| Inbox handler fails after a write | write rolled back to savepoint, failure counted | same | same |
| EF inbox handler in a transaction begun through EF | processed, no adoption | same | same |
| Receipts: 8 concurrent attempts on one key | 1 execution | 1 execution | 1 execution |
| Producer write while a 1500 ms inbox handler runs | waited 0 ms | 15 ms | 1655 ms |
| The same with a 1 s timeout and a 2500 ms handler | committed | committed | `SQLITE_BUSY` after 1051 ms |
| Writer behind an idle default transaction | committed in 1 ms | 10 ms | `SQLITE_BUSY` after 1052 ms |
| Duplicate message id | `SqlState` 23505 | `SqlState` null, `Number` 2627 | `SqlState` null, code 19/1555 |
| `CommandTimeout` with 7 s in the connection string | 7 | 7 | 7 |
| EF LINQ `OrderBy` on `DateTimeOffset` | translated | translated | `NotSupportedException` |

The SQL Server container used 858 MB at the sampled peak and the run took 27.8 s; PostgreSQL
peaked at 56 MB. Removing the receipt lock turned the one-execution proof red on each database
(a primary-key violation on PostgreSQL and SQL Server, `database is locked` on SQLite), as did
removing SQLite's first-statement lock or its completion fence. The prototype's dispatchers
opened a closed connection themselves, so the open-connection rule rests on the reasoning above.

## Consequences

- Messaging storage depends on no EF mapping. Consumers create the tables in their own migrations,
  from the published DDL text or through the optional mapping, and own the EF mappings that they
  write themselves, for read views or policy metadata. The
  [migration steps](../upgrading.md#messaging-outbox-and-inbox-move-to-gloamingmessagingpostgres)
  list what an EF consumer changes.
- Dead-letter reads are SQL under the caller's database visibility: EF query filters don't
  apply, and database grants and row security do. A consumer that scopes tenant recovery
  verifies equivalent PostgreSQL row policies under its recovery login or uses separate tenant
  stores.
- Backlog diagnostics observe the caller's statement visibility, including uncommitted writes in
  that transaction. Retention returns provisional counts; only the caller's commit makes deletion
  durable.
- The caller owns the inbox step's transaction, as the
  [design guide](../design.md#operation-and-transaction-ownership) and [0010](0010-durable-inbox.md)
  state. Outbox, inbox, due-intent, contribution, recurrence and workflow rows and command
  receipts are not staged for a later save; audit entries are ([0011](0011-explicit-transactional-audit.md)).
- An EF consumer awaits `EnqueueAsync` on its context's transaction, registers the Hosting
  connection source, names the table identity in the database package's registration, and
  expects `FailureRecorded`, not an exception, for an accounted publication failure; that
  exception reaches it only through the dispatcher's logger, and the stored row keeps only the
  failure code.
- The SQL Server claim needs an index in the claim's `ORDER BY` order. In the prototype a
  mismatched index spread 200 messages as [0, 0, 198, 2] over 2503 ms. Captured plans and locks
  later showed why: with a sort in the plan, or a selection of 16 or more routes, `UPDLOCK` held
  every row the claim read and `READPAST` made other workers see no work. The claim therefore
  reads the index without keeping locks and locks only the row it takes. The published DDL keeps
  the order, so that a claim can stop at its first message instead of sorting the backlog; with 65
  or more selected routes SQL Server may still sort.
- The SQL Server inbox processing step has the claim's shape, but it holds its lock while the
  handler runs, so it is stricter about where it locks. It locks through the clustered index: a lock
  on the primary key, where the claim's shape would put it, blocks the key ranges that intake locks,
  so a redelivery and a new identity just before the held one would wait for the handler. The
  clustered index is unique on the arrival time and the receipt, because a seek by time alone passes
  every delivery that arrived in the same instant, and thousands of them escalated to a lock on the
  whole table. This adds the 16 bytes of the receipt to each entry of the other indexes. The step
  names the pending index, whose included columns answer the whole predicate, because a read through
  the primary key, or one that looks up each entry in the table, can escalate in the same way. It
  runs without parallelism, because each thread would lock a delivery. The hints don't exclude a
  sort: with another key order in the pending index, a step can still lock the whole table when
  thousands of its candidates are processed before it reaches them. The cost is that a step fails
  when the pending index is missing or renamed, or when either index has other leading keys.
- SQL Server keys compare under a binary collation, and `=` ignores trailing spaces, so the
  shared key rule (`MessagingStorageRules.AdmitKey`) refuses a key or failure code that ends in a
  space on every database. The key columns are `nvarchar(256)`, the length the rule admits; the
  inbox primary key is nonclustered, because two such keys and the message id exceed the 900
  bytes of a clustered key. Handler errors that end the whole transaction (a deadlock,
  `XACT_ABORT`) leave no savepoint, so the processing step cannot charge them. Intake's
  `HOLDLOCK` key-range locks last until the caller's transaction ends, so two transactions that
  each take intakes of distinct identities in crossing key gaps, or that hold other locks, can
  deadlock, and SQL Server ends one with error 1205; on PostgreSQL such intakes never wait. The
  alternative, a plain insert that recognizes the unique violation (`Number` 2627 or 2601),
  would need a `SqlServerErrors` classifier under rule 4; the package keeps the locking check and
  leaves 1205 to the caller's retry policy. The
  [SQL Server package](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql)
  lists these differences.
- Workflow types and tenants are keys under the same rule, so they compare by exact spelling on
  every database. A competing turn waits for the open one, also for an uncommitted start
  ([0014](0014-bounded-durable-continuations.md)). On SQL Server a start holds a key-range lock as
  intake does, so transactions that each start several workflows can deadlock, and the caller's
  retry policy handles error 1205 there too.
