# 0050: Messaging storage seam

Date: 2026-12-15. Status: Implemented.

## Context

Gloaming supports PostgreSQL, SQL Server and SQLite, and callers with EF and without it, mostly on
Dapper. Those are two axes, data access and database. Six package sets must not follow from them, and
each database package must stay a standalone utility: a consumer never calls, implements or registers a
storage step.

Before this decision Messaging was EF-shaped in ways that only partly needed EF. The contracts sat in the
EF package and used EF only for the type parameter that names a module's store. Dispatch, intake and
processing already ran as plain ADO.NET commands. Enqueue staged a tracked row for the caller's later
save, with a process-wide registry of staged rows and a save guard to keep each row with its transaction.

The [library test](../conventions/library-design.md#library-test) applies: the consumer can call each
operation with its own connection and transaction without registering anything, it runs only when invoked
or installed, each guard protects against something outside the consumer's control, and the schema stays
the consumer's artefact. [0049](0049-package-boundaries-without-friend-access.md) applies too: shared code
is public API in the lowest owning package, never a copy.

## Decision

### One enqueue that writes on the caller's transaction

`IOutbox<TStore>.EnqueueAsync` takes the caller's `DbTransaction` and inserts the row at once. The same
contract serves every caller: a Dapper caller passes its own transaction, and an EF caller begins one
through its context and passes `GetDbTransaction()`. The message commits and rolls back with the business
change. No change tracker, registry or save guard is involved.

Two other contracts were rejected:

- **Only a synchronous EF `Enqueue` that stages a tracked row.** It needs the outbox mapped in the EF model
  with each database's column types and defaults, and so the six package sets. It also keeps the registry
  and the save guard, which only check the consumer's own tracked rows, and gives a Dapper caller nothing.
- **Both: staging for EF callers beside `EnqueueAsync` for the others.** It keeps all of that and adds a
  second way to produce the same row, with its own proofs. EF callers would gain only a synchronous call
  and one fewer round trip.

EF callers pay for it: enqueue is asynchronous, costs one more round trip than a row that joins the
`SaveChanges` batch, and writes the message before the business save. A caller that catches a failed save
and commits anyway commits the message, so the contract says to commit only when every write succeeded.

A store is a plain object bound to a table name and usable without registration. A registration method
only binds it under its key and records the table for [storage verification](0052-storage-verification.md).

### Transactions and connections come from the caller

An operation that fits in one transaction takes the caller's, and the caller commits. That includes the
inbox processing step and the reads. The outbox dispatcher needs several, a claim and then its outcomes, so
it takes an open connection without a transaction and begins its own there. It never opens, closes or
disposes the connection. The storage READMEs list each operation, what it takes and the isolation it needs
([PostgreSQL](../../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#transactions-and-isolation),
[SQL Server](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation),
[SQLite](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#transactions)), and
[0051](0051-persistence-model.md#operations-that-own-a-transaction) lists every operation that owns one.

**The processing step runs in the caller's transaction** so that an EF handler can use the
context that began it. With a batch size above 1 the hosted worker resolves the handler in
a separate scope for each delivery. For an EF handler the adapter's implementation of
`IInboxTransactionJoin<TStore>` joins that scope's context to the step's transaction through
EF's `UseTransactionAsync`.

The EF adapter's source begins the transaction through the step's context. Under
[row security](0041-postgres-tenant-row-security-scope.md#same-setting-same-tenant-adoption)
a protected context of the same application must have begun it through EF. The transaction
must still be open and carry the joining context's tenant under the same setting name.
A transaction begun directly with ADO.NET would be refused.

The two therefore answer differently. The dispatcher commits, so its results are durable outcomes. The step's
results become durable only with the caller's commit. An exception leaves the caller without a result. When a
completion or failure record is unconfirmed, the dispatcher's `OutboxOutcomeNotConfirmedException` names the
messages concerned and counts the confirmed outcomes.

**The dispatcher's transactions skip EF's transaction interceptors**, because it begins them with ADO.NET,
even on a connection that an EF context opened. EF's connection interceptors do run, at the open. This is
acceptable although it also skips the tenant setup of row security: a dispatcher serves every tenant, so it
belongs on a [tenantless lane](0041-postgres-tenant-row-security-scope.md#tenantless-lanes-with-exempt-role-policies),
where Gloaming installs nothing that could be skipped, or on a context without `UseRls` whose login the
outbox policies admit to its rows. The
[EF package](../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore/README.md#transactions-from-the-context)
says what a context with `UseRls` gets instead. Two shapes that would run the transaction interceptors were
rejected:

- **A consumer delegate that begins each dispatcher transaction through the context.** EF's wrapper stays
  current after its native transaction ends, so the delegate would also have to return the wrapper and the
  dispatcher to dispose it.
- **A callback after each ADO.NET begin.** Tenant setup is internal to the row security interceptor, so
  the callback would need it as new public API.

Both add surface so that the default `RlsScope.Transaction` reaches the dispatcher, where connection scope
already sets the tenant at the open.

### Shared sequences, and no provider interface

A database package owns its SQL and is usable alone. No storage step is publicly callable, no consumer
implements or registers one, and there is no cross-database SQL-dialect layer. A sequence that is the same
on every database lives once, in the lowest neutral package, as an abstract base class whose protected
steps Gloaming's database packages implement.

In `Gloaming.Messaging.StorageAuthoring` these are the bases of the outbox dispatcher, the inbox processor,
due intents, contribution sets, recurrence and workflows; in `Gloaming.CommandReceipts` it is the base of the
receipt stores. A base holds the control flow, the failure decisions, the instrumentation and the exceptions,
and each step is one database's statements, such as the claim. The consumer constructs and registers the
sealed class of its database and never sees a step. Enqueue, intake, retention, diagnostics and DDL are one
statement each or use a mechanism that differs per database, so each database package keeps its own. The
dead-letter readers and the registration methods stay per database too: what they share is statement text, not
a sequence of steps.

For the outbox, each database package implements one claim and one completion, each for up to as many messages
as the dispatch asks for, and the record of one failure. They differ by database because the safe statement
differs. PostgreSQL and SQLite claim and complete with one statement each. SQL Server uses one command for
each: the claim locks the messages in one statement and leases them in the next, and the completion updates
one message after another ([0009](0009-transactional-outbox.md#claim-publish-complete)).

The role interfaces, such as `IOutboxDispatcher<TStore>`, are no provider interface. They are operations
that the consumer, a Hosting worker or another store calls whole.

Protected members are visible to any assembly that derives from a base, so the bases are a provider seam in
fact. They are not a supported extension point: their documentation says so, and a step can change in any
release, together with Gloaming's own packages. Unlike the `.Internal` API that
[0049](0049-package-boundaries-without-friend-access.md) rejects, such a change is still a public,
versioned one, and a changed signature appears in the public API diff. What the bases withhold is a promise
of stability to third parties.

A prototype that ran one behaviour suite on all three databases showed that the seam needs no provider
interface. Rejected:

- **Public step interfaces**, one per capability, that a neutral sealed class calls. They need the same
  steps as the bases, so they save no code, but every step becomes a public operation: a caller could claim
  a row without completing it or record a failure for a claim it doesn't hold. Each step would need its own
  guards, documentation and proofs against the consumer's own calls. A consumer could also implement one,
  which makes it a persistence-provider layer that Gloaming would have to support.
- **A copy of each sequence in each database package.** Most of the code of a dispatcher or processor is
  the same on every database. Every change to cancellation, the publication deadline, failure accounting or
  logging would be made in each package, and only the shared suite would detect drift.
- **A sequencing helper that takes each storage step as a delegate.** It is a public step interface in
  another form.
- **A SQL-dialect object** (quoting, lock hints, clock, row limits) from which neutral code composes
  statements. The databases differ in steps and not only in strings: PostgreSQL intake repeats an insert
  and a comparison up to three times, while SQL Server intake takes a key-range lock and compares once.

Row security stays on PostgreSQL. Its steps would serve both the tenant interceptor and the deployment and
verification of policies, which one base cannot, so a port to another database would settle its own shape.

### The store key and the contracts in `Gloaming.Messaging`

`TStore` is an unconstrained type parameter that names one registration: its tables, options and policies.
Gloaming never resolves it. EF consumers use their context type by convention, others any marker type.
Command receipts use `typeof(TStore)` as the service key for `CommandReceiptStore`, so callers can select a
registration without making the store type generic.

`Gloaming.Messaging` holds the [role contracts](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md#role-contracts)
with their EF-free types, `StorageTable`, in its `StorageAuthoring` namespace the bases with the records
that their steps exchange, the
[rules that every store applies](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md#shared-storage-rules),
and the registration of handlers and failure policies. A module that owns a handler or a policy therefore
references no worker package.

Every write to a Messaging table is SQL sent at once, so there is no EF entity type for these tables, no
save guard and no save capability. The dead-letter readers use SQL too: a caller without EF needs them, and
EF's SQLite provider can't order by a `DateTimeOffset`. A consumer may map its own read views; storage never
consults them.

**Hosting is EF-free.** A worker resolves its role and a source that the consumer registers: an
`IOutboxConnectionSource<TStore>` yields an open connection, and an `IInboxTransactionSource<TStore>`
begins a transaction. The due-intent worker also takes its scopes from an `IDueIntentScopeSource<TStore>` of
`Gloaming.Messaging`, for which the consumer registers an implementation of its own or a fixed list, and the
recurring-intent worker likewise takes its generations from an `IRecurringGenerationSource<TStore>`. The
opt-in retention workers take their routes, lanes or scopes, each with a period, from an
`IOutboxRetentionSource<TStore>`, an `IInboxRetentionSource<TStore>` or an
`IDueIntentRetentionSource<TStore>`, for which the consumer likewise registers an implementation or a fixed
list. They delete only what is listed, with a cutoff from the host's clock. With a batch size above 1 the
inbox worker also awaits an `IInboxTransactionJoin<TStore>` in each delivery's scope, if one is registered.
The worker, not a consumer callback, sequences begin, step, commit and dispose, and
runs neither the step nor the commit twice. The commit goes through the source's object, so with a context
EF's interceptors still run. The connection source, transaction source and join interfaces live in
`Gloaming.Messaging`, so that the EF adapter implements them without referencing Hosting.

### Packages: one storage package per database, one thin EF adapter

- **One storage package per database**, `Gloaming.Messaging.Postgres`, `.SqlServer` and `.Sqlite`, with
  the stores, the DDL text of their tables and its verification. None references EF. The SQL Server and
  SQLite packages use the base ADO.NET types, so the caller's connection supplies the driver.
- **One EF adapter for all databases**, `Gloaming.Messaging.EntityFrameworkCore`: the dispatch connection
  from a context, a base class for inbox handlers, the two sources for the workers and the join that
  lets a delivery's context work in the step's transaction. It references no database package.
- **`Gloaming.Messaging.Hosting`** with the workers and **`Gloaming.Messaging.Cronos`** with the cron
  calendar, so that nothing else brings a host or Cronos.
- **One optional mapping package per database**, `Gloaming.Messaging.EntityFrameworkCore.Postgres`,
  `.SqlServer` and `.Sqlite`, so that an EF application's migrations create and alter the tables. It has no
  row class and no `DbSet`, and the stores don't use it. The SQL Server one references EF's SQL Server
  provider, because only the provider describes clustered indexes and included columns.

No package depends on Dapper: a Dapper caller uses its own extension methods on the same connection. The
[package dependency tests](../../tests/Architecture.Tests/PackageDependencyTests.cs) enforce these
references.

**The consumer owns the schema.** Each storage package publishes its DDL as text to copy into a migration,
and nothing runs it at startup. The text stays the reference: a table that a mapping creates passes the same
[verification](0052-storage-verification.md).

### No save guard

Writes happen at once, so no staged row waits for a later save. What remains guards against things outside
the consumer's control: the check constraints in the DDL, the dispatcher's lease token against concurrent
workers and crashes, and the refusal of a transaction that has ended.

A driver can't always tell that one has. Npgsql can hand out the same transaction object for the next
transaction on the connection, and Microsoft.Data.Sqlite doesn't learn of a `COMMIT` that is sent as SQL
text. The processing step therefore releases its savepoint after the completion, and a workflow's turn on
PostgreSQL sets one just before the workflow's handler. Both fail when consumer code ended the transaction
and took the savepoint with it. SqlClient notices only a transaction begun through its API, so the SQL
Server dispatcher asks the server whether the connection has one.

### ADO.NET convention

Every package that issues raw SQL follows the [raw SQL rules](../conventions/library-design.md#raw-sql) of
the library conventions, the command receipts, the event feeds and row security included. Their reasons:

- **The consumer's connection decides.** Commands take the connection's default timeout, so that one setting
  of the consumer bounds every storage command. On PostgreSQL and SQL Server, EF's own timeout setting
  doesn't reach them.
- **Driver types stay out** where the base types are enough, so that a package needs no driver reference.
  This is why the SQL Server and SQLite packages quote identifiers with a function of their own. Row security
  names an Npgsql type only for what the base types can't do: quote an identifier without a connection, read
  `No Reset On Close` from a connection string, and tell whether a connection or a transaction is Npgsql's
  own.
- **Error codes are read only where nothing else can tell.** `DbException.SqlState` identifies a unique
  violation only on Npgsql, so intake and a workflow's start avoid raising one instead of recognizing it. The
  one code that a store reads is PostgreSQL's for a missing savepoint, after consumer code ran.
- **A stored value has one form per database.** Microsoft.Data.Sqlite binds a `Guid` as text, and the stores
  find a row by that text, so the SQLite tables refuse an identifier in another form.

### One behaviour suite for every database

A contract that claims to be independent of the database is proven by one suite of abstract test classes,
which each database's own suite derives with a harness. The body never asks which database it runs on. The
[test strategy](../../tests/STRATEGY.md#shared-test-bodies) has the rules, and
[database support](../compatibility.md#database-support) says what runs where.

### Scope

The decision covers the outbox, the inbox, command receipts, due intents, contribution sets, recurrence and
workflows on PostgreSQL, SQL Server and SQLite, all with and without EF.

It doesn't cover row security on another database than PostgreSQL.
[0023](0023-logical-command-receipts.md) owns the receipt contract,
[0014](0014-bounded-durable-continuations.md) the workflow contract, and
[0028](0028-committed-feed-and-projection-generations.md) applies the same seam to the event feed.

## Consequences

- Messaging storage depends on no EF mapping. EF's query filters and command interceptors don't apply to
  it; database grants and row security do. A consumer that scopes recovery to a tenant verifies equivalent
  row policies under its recovery login, or uses separate stores per tenant.
- The caller owns the processing step's transaction, and retention counts and redrives are provisional
  until its commit. Audit entries are still staged for a save
  ([0011](0011-explicit-transactional-audit.md)).
- **SQLite serializes everything.** Its one write lock replaces row locks, so every operation that reads
  before it writes takes that lock with its first statement. Otherwise another writer could commit while a
  handler runs. Workers don't dispatch in parallel, and a running handler blocks every other writer. The
  [package README](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits) states the
  limits.
- **SQL Server needs its published indexes.** With a sort or a filter above the read, `UPDLOCK` keeps
  every row that a claim reads, and `READPAST` then hides that work from the other workers. A claim and a
  processing step therefore read the pending index without keeping locks and lock only the rows they take.
  They fail or slow down when [an index they use](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#keep-these-indexes)
  is missing or has other keys. Retention finds its batch only through the index of the finished rows, and
  inbox retention also seeks each receipt in the primary key, so that neither locks a pending row. A release
  of due intents and their retention work the same way. A call fails while an index that it reads is
  missing.
- **A SQL Server processing step locks through the clustered index** and not through the primary key,
  because it holds its lock while the handler runs, and intake, which locks key ranges of the primary key,
  would wait for it. That index is unique on the arrival time and the receipt ID, which adds the receipt ID
  to the entries of the other indexes.
- **SQL Server intakes and workflow starts can deadlock.** Each checks for its row under a key-range lock
  that lasts until the caller's transaction ends, so two transactions that each take several can end with
  error 1205, which the caller's retry policy handles. The alternative, a plain insert that recognizes the
  unique violation, would need a classifier of SqlClient's error numbers.
- **Retention waits for no row on PostgreSQL and SQL Server.** It passes a row that another transaction holds
  (`SKIP LOCKED`, `READPAST`), so with the published indexes it can't be one side of a deadlock over the rows.
  Waiting in a fixed order was rejected: it is safe only while every statement that locks several rows keeps
  to that order. The cost is that a short batch doesn't prove that nothing is left, and that on PostgreSQL the
  login needs `UPDATE` on one column, because PostgreSQL lets a login lock a row only when it may update one.
- SQL Server compares text of different length as if spaces followed the shorter one. So the shared key rule
  refuses, on every database, a key that ends in a space, which would equal the key without it, and one that
  holds a character below U+0020, which could be ordered before the key that it continues.
