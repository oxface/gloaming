# Package compatibility

Gloaming packages target .NET 11 (`net11.0`). Other requirements follow the packages an
application selects: the `.EntityFrameworkCore` packages need EF Core 11,
`Gloaming.Tenancy.EntityFrameworkCore.Postgres` also Npgsql's EF Core provider 11 (and with it
Npgsql 11), `Gloaming.Messaging.EntityFrameworkCore.SqlServer` also EF Core's SQL Server provider 11
(and with it Microsoft.Data.SqlClient). `Gloaming.EntityFrameworkCore.Sqlite`, and the SQLite
mapping packages of command receipts and Messaging, which bring it, also need EF Core's SQLite
provider 11, without a native SQLite library. The PostgreSQL and SQL Server mapping packages of
command receipts and the PostgreSQL mapping package of Messaging need EF Core Relational and no
provider. `Gloaming.CommandReceipts.Postgres`, `Gloaming.EventSourcing.Postgres` and
`Gloaming.Messaging.Postgres` need only Npgsql 11, `Gloaming.EventSourcing.Sqlite` only
Microsoft.Data.Sqlite 11, which brings a native SQLite library, and `Gloaming.Messaging.Cronos` only
Cronos, none of them with EF. `Gloaming.Messaging.Kafka` needs Confluent.Kafka 2 and
`Gloaming.Messaging.RabbitMQ` RabbitMQ.Client 7. The `.SqlServer` and `.Sqlite` storage packages of
command receipts and Messaging bring no driver: they use the caller's connection, so your project
references the driver itself. They are proven with
Microsoft.Data.SqlClient 8 and Microsoft.Data.Sqlite 11. SqlClient 8 brings a
`Microsoft.Bcl.Cryptography` with a known advisory
([GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)), so also reference a
version that the advisory lists as patched, until a newer driver brings one. The `.AspNetCore`
packages need the ASP.NET Core 11 shared framework, the `Gloaming.Agents.*` packages Microsoft
Agent Framework 1 and `Gloaming.Evaluations` Microsoft AI Evaluation 11. Packages such as
`Gloaming.Events.History`, and the `Gloaming.AdoNet` and `Gloaming.StorageVerification` packages that
the storage packages bring, depend on no external package. Each package's nuspec lists its minimum
versions. Package selection, application composition and migration ownership remain with the
consumer. Native MAF owns workflow scheduling, request correlation and checkpoint serialization;
consumers compose their own native graphs.

## Pre-1.0 versions

The 0.x line is under active development: minor releases may change public interfaces or
supported native dependencies. Patch releases are intended for compatible repairs. Review the
[changelog](../CHANGELOG.md) for every upgrade: its breaking changes name what changed. Then
follow [Upgrading](upgrading.md). Pin exact package versions and retain dependency locks.
Published versions claim no compatibility with unpublished development snapshots. CLR
AssemblyVersion remains 1.0.0.0 for the reasons below; it does not promise product maturity.

Two kinds of addition to the public API have a rule of their own:

- **A new member of an interface that Gloaming implements and an application only uses** can come
  in any release, also a patch release, and is not recorded as a breaking change, as long as its
  name is new to the interface. If you implement such an interface yourself, for example as a test
  double, add the member there. An interface that the documentation lets you implement, such as a
  calendar or a transaction source of your own, is not one of these.
- **An overload beside an existing method or constructor, a new optional parameter, or a required
  parameter that becomes optional** is recorded as a breaking change when code that compiled can
  stop compiling: for example a `var` that takes its type from the call, a method group without a
  delegate type, or a call that becomes ambiguous. The release notes and [Upgrading](upgrading.md)
  then say what to write instead.

Before 1.0, Gloaming does not guarantee that a release reads data stored by an earlier Gloaming
version. Gloaming-owned stored formats (technical rows, columns, JSON envelopes and ledgers,
lock framing) may change in a minor release without a retained-data fixture, conversion or
repair. Consumers own their migrations and decide whether to migrate, drain or discard such data.

## Dependency baseline

| Dependency | Repository pin and package-smoke baseline |
| --- | --- |
| .NET SDK / target | See the SDK in `global.json` at the release tag, with patch roll-forward / net11.0 |
| MAF AI, Abstractions and Workflows | See the `Microsoft.Agents.AI`, `Microsoft.Agents.AI.Abstractions` and `Microsoft.Agents.AI.Workflows` pins at the release tag |
| EF Core and Relational | See the `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` pins at the release tag |
| Npgsql EF / Npgsql | See the `Npgsql.EntityFrameworkCore.PostgreSQL` and `Npgsql` pins at the release tag |
| Microsoft AI Evaluation / Reporting | See the `Microsoft.Extensions.AI.Evaluation` and `Microsoft.Extensions.AI.Evaluation.Reporting` pins at the release tag |
| PostgreSQL provider proofs | PostgreSQL 18 at the image digest `PostgreSqlFixture` pins |
| SQL Server provider proofs | SQL Server 2022 at the image digest `SqlServerFixture` pins, with EF Core's SQL Server provider and Microsoft.Data.SqlClient 8 |
| SQLite provider proofs | The e_sqlite3 of SQLitePCLRaw.bundle_e_sqlite3 3, through Microsoft.Data.Sqlite.Core 11 and EF Core's SQLite provider |

The [central pins](../Directory.Packages.props) and [SDK selection](../global.json) define
the exact inputs. Support for other dependency/provider combinations requires their own
proofs. A source pin or successful build alone does not certify native persisted data.
The [package smoke](../tests/PackageSmoke/README.md) restores the selected version of every
package from the packed archives. Hosted acceptance is a separate verification.

A release requires the dependency versions it was tested with. Minimums can rise in any release,
patch releases included, so take the .NET release-train update before the Gloaming one.

Sibling dependencies use the SDK's ordinary minimum-version metadata, without exact pins or
upper bounds. Consumers pin selected roots and retain locks. The package smoke restores every
Gloaming package at the reviewed release version; mixed versions are not certified by that
result. Package SemVer is independent of MAF and of application product versions. Dependency
minima are resolution constraints, not a promise that arbitrary future versions or native
formats are compatible.

## Database support

The provider-neutral EF packages reference EF Core Relational and no database provider. Each one has
a single behaviour suite, written once as abstract xUnit classes in a project under the family's
`tests/Behaviour` and derived by one suite per database: the family's PostgreSQL suite,
`<Family>Sqlite.Tests` and `<Family>SqlServer.IntegrationTests`. EventReactions, which runs no SQL,
has only the SQLite suite, which holds its tests itself. Each derived suite supplies a provider
harness from [`TestSupport.EntityFrameworkCore`](../tests/Support/EntityFrameworkCore/). The table
states what those suites prove. Where a database behaves differently, a proof of its own asserts
that, and the difference is listed below the table.

| Package | Proven on PostgreSQL, SQL Server and SQLite | Not proven on every database |
| --- | --- | --- |
| [`Gloaming.EntityFrameworkCore`](../src/Gloaming.EntityFrameworkCore/tests/Behaviour) | The save coordinator runs a model-selected capability before the write, and a refusing one writes nothing and leaves the transaction usable. `CallerTransaction.FindOpen` returns the context's open transaction, begun at ReadCommitted or Serializable, and null without one, after a commit through EF and, while EF still holds it as current, after a native commit, rollback or dispose or after its connection closed or reopened. `CallerTransaction.JoinAsync` refuses a transaction that was natively committed, rolled back or disposed and leaves the context on its own connection. `CreateContextAsync` disposes the new context and throws when the transaction was committed or rolled back while the factory ran. | — |
| [`Gloaming.Tenancy.EntityFrameworkCore`](../src/Gloaming.Tenancy/tests/Behaviour) | Ownership filtering of reads and protected-write validation for GUID, relational and JSON complex-value owners, saves and rollback; supported and rejected mappings under each provider's model conventions. | PostgreSQL only: column types and lengths in `information_schema`; row-level security (`.Postgres`). |
| [`Gloaming.Auditing.EntityFrameworkCore`](../src/Gloaming.Auditing/tests/Behaviour) | Staging, explicit commit and rollback, the guard's refusal of an edited or deleted audit and of an unsaved audit outside its staging transaction, staging in a natively ended transaction, details at the admission limits and text at the length bound, and the removal statements of the package's README, which delete only entries before the cutoff, the oldest first, in bounded batches. | PostgreSQL only: index definition, JSONB rendering size, a retry after the server ends the session, and a removal statement under a login with only `SELECT` and `DELETE`. SQL Server only: columns that round the audit's values. |
| [`Gloaming.Agents.EntityFrameworkCore`, `Gloaming.Agents.Workflows.EntityFrameworkCore`, `Gloaming.Conversations.EntityFrameworkCore`](../src/Gloaming.Agents/tests/Behaviour) | History, checkpoint and transcript persistence, restoration, branches and isolation, byte budgets, atomic rollback, the unique sequence index, coordinated adoption, lifecycle boundaries and the refusal of a store read or write after the transaction ended underneath EF. The transcript removal: batches that take the oldest entries first across a partition's conversations, the cutoff, other partitions' entries and the last entry of each conversation staying, the caller's rollback, and its refusal without a transaction or beside an ambient one. The removal of history snapshots and checkpoints has the same proofs for one conversation, where the newest rows of each session and the named ones stay, and a workflow that waits for an answer goes on after it; see **Agent history and checkpoint removal** below. For the numbering of a transcript from which entries are removed, see **Transcript heads** below. | PostgreSQL only: append-only grants on the runtime role, which for the heads of a transcript also has `UPDATE` on `last_sequence` alone, and the three removals under a login with only `SELECT` and `DELETE` on the entries, the snapshots and the checkpoints and no right on the heads. PostgreSQL and SQL Server only: concurrent unlocked appends colliding on a sequence, consumer lock acquisition, cancelling a store call while its statement waits on a lock, a transcript removal beside appends in open or older `ReadCommitted` transactions (on SQL Server also with `READ_COMMITTED_SNAPSHOT` off), the refusal of a transaction begun as `ReadUncommitted` by all three removals, and that with the index of the transcript's README a batch which is small against its partition reads only its own entries. SQLite only: a cancelled history store that waits for the write lock ends at the command timeout, and the refusal of a restored session key that is blank, too long or ends in a space, which depends on nothing the database does. |
| [`Gloaming.EventReactions.EntityFrameworkCore`](../src/Gloaming.EventReactions/tests/EventReactionsSqlite.Tests) | None: the package runs no SQL. | SQLite only: ordered capture, source selection, registration, saves with their rollback, a save that stays in the caller's uncommitted transaction, and the refusal of pending events after the transaction ended underneath EF. |
| [`Gloaming.EventSourcing.EntityFrameworkCore`](../src/Gloaming.EventSourcing/tests/Behaviour/EventStore) | Appends and payload admission, constraint names and key queries, history reads, inline state, rebuilding and its save, and regeneration. | The committed feed is not an EF package: see **Committed feed** below. On SQLite only, because the outcome depends on nothing the database does: registration, a second storage configuration of one row type, key mappings the model rejects, a stream key with a null component, the navigations and owned types of an inline state row, and refused appends, history reads, rebuilds and regenerations. Also on SQLite only: the refusal of a load, an append, a rebuild, and a history or inline state read after the transaction ended underneath EF, and an append in a transaction begun outside the context. PostgreSQL and SQL Server prove the refusal after such an ending only for an inline state read with a cancelled token. PostgreSQL only: faults that only PL/pgSQL can raise with SQLSTATE 40001 or 40P01. PostgreSQL and SQL Server only: competing writers, conflict classification and retries, and cancelling a load, a history or inline state read or a rebuild while a statement of its waits on a lock. |
| [`Gloaming.Messaging.EntityFrameworkCore`](../src/Gloaming.Messaging/tests/Behaviour/Storage/CallerBehaviour.cs) | What the outbox and inbox do on a context's transaction and on the connection the adapter opens, with the database's storage package: enqueue, intake, a processing step, dead letters and retention that commit or roll back with the context's transaction and its business write; dispatch, a recorded failure, and a claim that other dispatchers contest. [The hosted inbox worker with a batch size above 1](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfInboxWorkerBehaviour.cs): a context for each delivery joins the step's transaction, and a failed delivery's rows are not stored with the others'. [The hosted due-intent worker in two hosts](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfDueIntentBehaviour.cs): both drain one backlog of two scopes, each occurrence is released once and no failure is logged. [The hosted recurring-intent worker](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfRecurrenceBehaviour.cs): two hosts drain one backlog of two generations, and one host drains one with the due-intent worker beside it on the same store. Each passed occurrence is planned once and no failure is logged; beside the due-intent worker each also reaches the outbox once. [The hosted retention workers](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfRetentionBehaviour.cs), with a cutoff later than every finished row: for each of the three tables two hosts delete one backlog with no failure logged, and unfinished rows and those of an unlisted key stay; beside the dispatcher, the inbox processor or the releaser of due intents, each deletes what that one finished and leaves waiting, leased, dead-lettered and pending rows; each deletes over a context with a retrying execution strategy. What the EF inbox handler base saves with its delivery, and its refusal to save after its handler ended the transaction underneath EF. The other storage behaviours are proven with the plain driver only (**Messaging storage** below). | On SQLite only, because the outcome depends on nothing the database does: each context dispatches on a connection of its own, and a dispatch on a context whose connection is open is refused. A failed save takes the writes of the scheduling stores back with it: due intents, contribution sets and recurrence on all three databases. On PostgreSQL and SQL Server only: a caller who cancels while the adapter opens a connection receives the cancellation. On SQL Server only: a delivery on another transaction than the context's is refused, and a handler's own save on a context without a transaction is not stored. |

**Transcript heads.** An application that removes old transcript entries also maps the
[heads of its conversations](../src/Gloaming.Conversations/Gloaming.Conversations.EntityFrameworkCore/README.md#removing-old-entries).
The suites of Agents and Conversations prove the following about them:

- **All three databases:** an append continues the numbering of a conversation that has no head, or
  whose head is behind its entries. It saves the entry and the head and nothing else that the caller
  tracks, and the caller's rollback leaves the head unchanged. After all entries of a conversation
  were deleted, the next append continues if the head was kept and was up to date before the last
  entry was deleted, and gets 1 if the head was deleted too. One more append before the deletion
  brings a head up to date that is missing or behind. Without the heads mapped, an append sends two
  commands, which name only the entries.
- **An append from an older view of the conversation** is refused, with and without a removal
  meanwhile, and the next append gets an unused number. PostgreSQL proves it at `RepeatableRead`,
  `Snapshot` and `Serializable` beside `ReadCommitted` transactions, and with every transaction at
  `Serializable`; SQL Server at `Snapshot`; SQLite in a deferred transaction that the application
  begins itself.
- **PostgreSQL and SQL Server only,** at `ReadCommitted`, with and without a removal meanwhile: an
  append that chose its number before later appends committed is refused, and one that chooses it
  after them gets the next number, also in a transaction that began before them. SQL Server proves
  both also with `READ_COMMITTED_SNAPSHOT` off. An append to a conversation that has a head sends two
  commands.
- **PostgreSQL only:** the changeover from hosts that don't map the heads. A `RepeatableRead`
  transaction that read before the last append of such a host can take the number of a removed entry;
  one that began after it is refused a used number.
- **SQL Server only:** with multiple active result sets, a refused append can already have written its
  entry in the open transaction, and the caller's rollback removes it. This is proven for an append
  that chose its number before later appends and a removal committed.
- **SQLite only,** because the outcome depends on nothing the database does: a removal whose model
  doesn't map the heads is refused before any command.

**Agent history and checkpoint removal.** An application can remove old rows of both stores,
as the [family's guide](../src/Gloaming.Agents/README.md) says under "Removing old rows". Beside what the
table says, the Agents suites prove the following:

- **All three databases:** a request that waits for an answer is answered with its own history when its
  checkpoint and its snapshot were named, although later turns left newer rows. Without its checkpoint
  the answer is refused, and without its snapshot the turn fails; the model is not called in either
  case. A session whose snapshot was removed can't run.
- **PostgreSQL and SQL Server only:** the `DELETE` of a removal waits for a row that another transaction
  holds, deletes it if that one rolls back, and ends at a cancellation or the command timeout. SQLite
  proves that end at the timeout in a deferred transaction that the application begins itself.
- **PostgreSQL only:** a job that waits for the lock of the turns inside its transaction sees at
  `RepeatableRead` and `Serializable` what was current before the wait, and deletes the checkpoint that a
  turn has made current since. At `ReadCommitted`, or with the lock taken before the transaction begins,
  that checkpoint stays.
- **SQLite only,** because the outcome depends on nothing the database does: in what the pinned MAF
  writes, `ReadSnapshotIds` finds the snapshot of an agent in a nested workflow, and in a workflow that is
  hosted as an agent without a checkpoint store of its own. With one, the session or the outer checkpoint
  refers to another checkpoint, and it finds none.
- **A late checkpoint under a removed sequence,** which the minimum age in the
  [package's guide](../src/Gloaming.Agents/Gloaming.Agents.Workflows.EntityFrameworkCore/README.md)
  excludes: PostgreSQL stores it at `ReadCommitted`, `RepeatableRead` and `Serializable`, and SQL Server
  at `ReadCommitted`. SQL Server at `Snapshot`, and SQLite in a deferred transaction, refuse it. With a
  cutoff that keeps to the minimum age, the unique index refuses it on PostgreSQL and SQL Server at
  `ReadCommitted`, and on PostgreSQL at `RepeatableRead`.

**Committed feed.** The feed contract is in `Gloaming.EventSourcing` and is implemented by one
ADO.NET package per database:
[`Gloaming.EventSourcing.Postgres`](../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md)
and [`Gloaming.EventSourcing.Sqlite`](../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Sqlite/README.md);
SQL Server has none. One [shared feed suite](../src/Gloaming.EventSourcing/tests/Behaviour/Feed/EventSourcing.FeedBehaviour.csproj)
proves both, with the EF projection runner. The refusal of a blank activation name or generation runs
on SQLite only, because it depends on nothing the database does. SQLite's contract is weaker: one
position per row, version-order capture and turns that hold the single writer, as its README states.

**Messaging storage.** The Messaging rows don't follow the pattern above. Outbox and inbox storage
is one ADO.NET package per database:
[`Gloaming.Messaging.Postgres`](../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md),
[`Gloaming.Messaging.SqlServer`](../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md)
and [`Gloaming.Messaging.Sqlite`](../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md).
The same [storage behaviour suite](../src/Gloaming.Messaging/tests/Behaviour/Storage) proves each
one in full with the plain driver. Through an EF context on all three databases, and through the
Dapper sample's code on PostgreSQL, only the cases about
[what the caller brings](../src/Gloaming.Messaging/tests/Behaviour/Storage/CallerBehaviour.cs) run
again: its transaction, its dispatch connection and its business writes. The stores take a native
transaction or connection from every caller, so the other cases are not repeated. The proofs with
competing writers, which need two open transactions, run on PostgreSQL and SQL Server through the
plain driver, and on SQL Server again with `READ_COMMITTED_SNAPSHOT` off. On SQLite the plain
driver's caller transactions begin deferred and EF's begin `IMMEDIATE`. Where SQL Server behaves
differently, its README lists the
[differences](../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql):
intakes of distinct identities that can deadlock and handler errors that end the whole transaction
going uncharged. Keys, failure codes and payload comparison follow one rule on all three databases.
The [SQLite package](../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits) states
what one database writer changes. The storage behaviour suite proves due intents on all three
databases. PostgreSQL and SQL Server alone prove that a release passes the occurrences that another
transaction holds, how a release and retention read a large table, and which rows retention locks.
SQL Server alone proves the operations at compatibility levels 100, 120, 130 and 160, and that a
release which fails with a database error stores nothing even if the caller commits; after a
cancelled or timed-out one the caller
[has to roll back](../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#due-intents).
The suite proves recurrence on all three databases, with competing planners and stops. PostgreSQL and
SQL Server alone prove that generations don't wait for each other and that planning and stopping
refuse another isolation level; SQL Server alone the operations at those four compatibility levels
and that planning waits for an open registration. The suite proves contribution sets on all three
databases, with competing contributions and timeouts. PostgreSQL and SQL Server alone prove that sets
don't wait for each other and that adding and timing out refuse another isolation level; SQL Server
alone the operations at those four compatibility levels and that adding waits for an open
registration. Workflows have their own
[behaviour suite](../src/Gloaming.Messaging/tests/Behaviour/Workflow) on the three storage packages,
whose READMEs list what differs. It proves on all three databases which completed workflows
[retention](../src/Gloaming.Messaging/docs/workflows.md#retention) deletes, and what a late start,
reply or signal then does. PostgreSQL and SQL Server alone prove that retention passes a workflow that
another transaction holds, the refusal of
another isolation level and two equal starts that both found no row; SQL Server alone the deadlock
between transactions that each start several workflows; SQLite alone a deferred transaction beside
an open turn; PostgreSQL alone retention under a login with the documented
grants and row security policies, turns under tenant row security, stored rows continued by a replaced
deployment and a turn killed before commit. `Gloaming.Messaging.Postgres` and
`Gloaming.Messaging.EntityFrameworkCore.Postgres` need PostgreSQL 16 or later, for the
[`IS JSON`](https://www.postgresql.org/docs/16/functions-json.html#FUNCTIONS-SQLJSON-MISC) predicate
in the check of the recurrence table. No suite runs on PostgreSQL 16, so this statement rests on
PostgreSQL's documentation of the predicate.

**Outbox dispatch and retention.** The storage behaviour suite proves the dispatch of one message
and of several at once on all three databases. Each database's own suite proves how its dispatch
statements read the table. PostgreSQL and SQL Server alone prove which messages those statements
lock, that dispatches don't deadlock over the messages they share, and that retention passes a row
that another transaction holds. SQL Server alone proves a dispatch at compatibility levels 100, 120,
130 and 160. PostgreSQL alone proves that a login with the documented grants and row security
policies can run each retention, which [needs `UPDATE` on one
column](../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#outbox-retention).

**Command receipts.** The receipt store is one ADO.NET package per database:
[`Gloaming.CommandReceipts.Postgres`](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.Postgres/README.md),
[`Gloaming.CommandReceipts.SqlServer`](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.SqlServer/README.md)
and
[`Gloaming.CommandReceipts.Sqlite`](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.Sqlite/README.md).
One [shared receipt suite](../src/Gloaming.CommandReceipts/tests/Behaviour) proves each of them with
the plain driver: replay and conflict, one execution under concurrent attempts, rollback, keys that
differ only in case or Unicode form, the text rule and size budgets, the refusal of a transaction
that was committed or runs beside an ambient one, and the registration and verification of the
table. The same suite proves that a migration from each EF mapping package creates the table of the
DDL text. All three prove that a cancelled store call whose statement waits on a lock reports the
caller's cancellation. On SQLite the statement waits until the command timeout. PostgreSQL and SQL
Server alone prove the refusal of another isolation level, and what `AcquireAsync` throws for each
way in which the driver reports that its lock statement was cancelled; PostgreSQL and SQLite alone
that each statement which fails after the cancellation is reported as the cancellation. SQL Server
alone proves one lock for every spelling of a table's name; SQLite alone the refusals that a
deferred transaction meets beside another writer, and that the table refuses an operation ID in
another form. Receipts that commit and roll back with changes saved by an EF context are proven on
PostgreSQL only.

**Storage verification.**
[`Gloaming.StorageVerification`](../src/Gloaming.StorageVerification/README.md) has one package per
database that compares a live table with the DDL text. The suites of the families that ship the
tables prove the comparison. The Messaging storage suite does so in full on PostgreSQL, SQL Server
and SQLite, with
[shared classes](../src/Gloaming.Messaging/tests/Behaviour/Storage/TableVerificationSuite.cs) that
break each column, key, check and index of every Messaging table. The receipt suite proves on
all three that the receipt table is compared too. Both prove on all three that a registration
records its tables for the one call, whatever else is registered under the same key. The storage
composition suite proves that call over two families:
[an outbox and receipts](../tests/StorageComposition.Tests/RegisteredStorageTests.cs) on SQLite, and
[an outbox and tenant row security](../tests/StorageComposition.Tests/RowSecurityStorageTests.cs) on
PostgreSQL. PostgreSQL alone proves the
[registration of tenant row security](../src/Gloaming.Tenancy/tests/TenancyPostgres.Tests/RegisteredRowSecurityTests.cs),
and of [a tenantless lane](../src/Gloaming.Tenancy/tests/TenancyPostgres.Tests/RegisteredLaneTests.cs),
which no other database has. All three prove cancelling a comparison that waits on a lock; on SQLite
outside WAL mode the wait is not interrupted and ends at the command timeout. PostgreSQL and SQL
Server alone prove what a login without the needed right gets; SQLite alone that a file opened
read-only is enough. Driver calls that end otherwise after the cancellation are proven without a
server: the begin and the read of a table's description for the shared steps and SQLite's own, and
each statement that the SQL Server verification sends before that read. The other cases of how the
one call
[orders and combines several verifications](../src/Gloaming.StorageVerification/tests/StorageVerificationSqlite.Tests),
such as two tables with one name, are proven on SQLite only, because they depend on nothing the
database does.

The SQL Server suites start one SQL Server 2022 container each, from the image digest that
[`SqlServerFixture`](../tests/Support/SqlServer/SqlServerFixture.cs) pins, and create every database
with `READ_COMMITTED_SNAPSHOT` on, except that the CommandReceipts suite runs its receipt proofs
with it off and repeats those of attempts beside each other with it on, that the EventSourcing
suite and the Messaging storage suite repeat their competing-writer proofs with it off, and that the
Agents suite repeats with it off the proofs of a transcript removal beside appends; with it off,
SQL Server's default for a new database, a read outside a writer's open transaction waits for that
writer. The SQLite suites use one database file per proof and need no server.

**Mapping JSON.** Npgsql maps a `JsonElement` property, such as `AuditRecord.Details` or
`StoredEventRecord.Payload`, to `jsonb`. The SQL Server and SQLite suites map it as text
(`nvarchar(max)` on SQL Server 2022, `TEXT` on SQLite) with a value converter; that is the mapping
they prove:

```csharp
audit.Property(row => row.Details)
    .HasColumnType("nvarchar(max)")
    .HasConversion(
        new ValueConverter<JsonElement, string>(
            value => value.GetRawText(),
            text => JsonElement.Parse(text, default)),
        new ValueComparer<JsonElement>(
            (left, right) => left.GetRawText() == right.GetRawText(),
            value => value.GetRawText().GetHashCode(StringComparison.Ordinal),
            value => value.Clone()));
```

Admission applies the same JSON rules on every database, including those that only JSONB
needs, such as rejecting a repeated property name. The size budget counts the UTF-8 bytes of the
JSON text as given, the same on every database, so a value one store accepts is accepted on every
database with the same budget ([size budget](../src/Gloaming.Json/README.md#size-budget)).

**SQL Server limits:**

- Text keys compare under the column collation. With SQL Server's default case-insensitive
  collation, keys in a table written through EF match when they differ only in case: agent,
  checkpoint and transcript scopes, text tenant owners, audit subject keys and others. A
  case-sensitive collation keeps them apart. The suites show the match for transcript keys, for the
  ownership read filter, and for the conversation key of a history or checkpoint removal, which then
  deletes old rows of both conversations. The ownership save guard compares exactly and refuses to change the
  matched row as foreign. Under every collation, `=` pads the shorter text with spaces. Messaging's
  shared key rule and the agent, checkpoint and transcript stores refuse a trailing space and
  characters below U+0020. Command receipt keys also refuse a trailing space. For text tenant owners
  and other keys whose rules allow trailing spaces, reject or normalize them yourself.
- SqlClient leaves `DbException.SqlState` null. `EventStreamConflicts.IsStreamConflict(failure)`
  recognizes a lost concurrency-token update there, but not a lost insert, which arrives as error
  2627 or 2601. Pass an `IUniqueViolationClassifier` that checks those numbers to
  `IsStreamConflict(failure, classifier)`, and set it as
  `AggregateRegenerationOptions.UniqueViolations` so `AggregateRegenerator` retries a lost
  inline-state insert.
- SQL Server orders a `uniqueidentifier` by its last six bytes first, which are random in a
  version 7 GUID, so event ids don't land near each other in the primary key index there.

**SQLite limits:**

- EF's SQLite provider stores `DateTimeOffset` as text. It translates an equality comparison, but
  not a range comparison (`InvalidOperationException`) or an ordering (`NotSupportedException`).
  The transcript removal compares and orders the stored text instead, which is right for the UTC
  times that an append stores. A consumer query that uses a range or an ordering on one, such as the
  audit subject timeline ordered by `OccurredAt`, throws; order in memory.
- One writer at a time. Microsoft.Data.Sqlite begins transactions `IMMEDIATE` by default, which takes
  the database write lock at `BEGIN`, so a second such writer waits up to the busy timeout and then
  fails with `SQLITE_BUSY`. Proofs that need a losing concurrent writer with such transactions instead
  assert that the competitor's `BEGIN` fails with `SQLITE_BUSY` while the first transaction is open,
  so conflict classification and retries are not exercised on SQLite. A deferred transaction begins
  without the lock. If another writer commits after it has read, its own write fails with
  `SQLITE_BUSY_SNAPSHOT`, as the proof of a transcript append from an older view asserts.
- Every string and `Guid` column is `TEXT` with no declared length, so the key length limits hold
  only through the packages' own checks. A time is `TEXT` in a table written through EF and
  `INTEGER` in a table that Gloaming writes with SQL.
- EF's SQLite provider ignores a configured schema (EF provider behaviour; the suites drop the
  schema rather than prove it), so two mappings with one table name in different schemas would
  share a table.

## One Gloaming version

Use the same version for every Gloaming package an application references. Mixed Gloaming
versions are unsupported. Every Gloaming assembly keeps `AssemblyVersion` 1.0.0.0, so the
runtime loads a package from one release beside a sibling from another without a load error.
A sibling member that changed between the two releases can then fail at run time with
`MissingMethodException` or `TypeLoadException`, or behave as the other release defines it.
Shipped packages grant internal access only to their own test assemblies
([package boundaries](adr/0049-package-boundaries-without-friend-access.md)), so no package reads
a sibling's internal members; the
[architecture tests](../tests/Architecture.Tests/PackageDependencyTests.cs) enforce this.

Restore does not enforce the rule: a minimum-version sibling dependency accepts any newer
sibling. Keep the versions aligned with one version source, such as one MSBuild property used
by every Gloaming `PackageVersion`, or update them together in one dependency-update group, such
as this Renovate package rule:

```json
{
  "matchPackageNames": ["Gloaming.*"],
  "groupName": "gloaming"
}
```

## Four separate obligations

| Obligation | Review and consumer responsibility |
| --- | --- |
| Public interfaces | The package smoke must restore and build against the selected archives. Record removed or breaking interfaces in the release's change notes. |
| Native checkpoints | Yours to check, because Gloaming executes no retained fixture. Keep checkpoints that your application stored, and before you deploy another MAF version, restore them unchanged with the same graph/executor/agent/port identities, closed message types, state scopes/keys and serializer metadata. |
| Stored payloads | Keep retained readers for application envelopes, visible transcript payloads, audit details and native messages. Gloaming does not choose business payload schemas or convert native formats. |
| EF mappings | Review native final models and migration SQL, provider behavior, save enforcement, runtime grants and atomic rollback. Consumers retain and deploy their migrations. |

Library assemblies retain `AssemblyVersion` **1.0.0.0** for this compatible package line.
Package/File/Informational versions remain separate; informational metadata identifies the
selected package version and full source revision. An
[architecture test](../tests/Architecture.Tests/PackageDependencyTests.cs) checks each shipped
assembly's version. An assembly-identity change requires a
separate compatibility decision; changing package versions must not accidentally change
persisted CLR identities. This is not a custom assembly resolver or a promise that native
MAF accepts every historical format. MAF's own assembly versions remain MAF-owned.

Applications must also preserve their own CLR identities independently of product branding
and release versions. Relocating nested prepare/result executors or generic message types
can invalidate a checkpoint even when their short IDs remain unchanged. A compatible
library change does not justify a cosmetic application checkpoint-contract bump.

## Native history and checkpoint guarantees

The [history provider](../src/Gloaming.Agents/Gloaming.Agents.EntityFrameworkCore/README.md)
stores native session state under `gloaming:history:` plus the caller's agent key. That
state retains a session key and exact immutable snapshot head. Reads include the
partition, conversation, agent, session and selected snapshot; missing references fail.
The [checkpoint store](../src/Gloaming.Agents/Gloaming.Agents.Workflows.EntityFrameworkCore/README.md)
reads the selected partition/conversation/session/checkpoint and retains raw native JSON text.
Neither store falls back to latest history or another partition. Store partition keys grant
no authority; admission and business head selection remain consumer-owned.

The [execution helper](../src/Gloaming.Agents/Gloaming.Agents.Workflows/README.md)
matches the pending request ID, declared request/response identities and typed payload before
responding. Native deserialization/restoration failures propagate; no checkpoint conversion,
silent retry or alternative graph is supplied. No retained native checkpoint or history
fixture is executed; data written by earlier MAF or Gloaming versions is not certified. Caller rollback/context disposal, cooperative cancellation,
uncertain commits and model/tool effects require the documented operation lifecycle.
