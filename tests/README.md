# Proof ownership

Library tests live beside their owning family in `src/Gloaming.*/tests`. Root `tests/` covers
cross-family composition and repository architecture and owns the shared test support
projects in [`tests/Support`](Support/). Wholesale owns its application and runtime suites.
The solution includes every native test project. Fixtures are test-owned consumer code; only
the workflow deployment fixture runs as a process. Proofs follow the
[pre-1.0 stored-data rule](../docs/conventions/repository.md#validation-and-compatibility).

Suites share code through `ProjectReference` rather than by compiling another project's
source files. Shared test code lives in ordinary non-packable class libraries; their names
do not start with `Gloaming.`, the prefix that makes a project under `src/` a package:

| Project | Contents | Consumers |
| --- | --- | --- |
| [`TestSupport.EntityFrameworkCore`](Support/EntityFrameworkCore/TestDatabases.cs) | The PostgreSQL and SQL Server implementations of `TestDatabase`; it references the SQLite project below. | Shared behaviour suites and the database suites that derive them. |
| [`TestSupport.EntityFrameworkCoreSqlite`](Support/EntityFrameworkCoreSqlite/TestDatabase.cs) | `TestDatabase` and its SQLite implementation: an EF provider, a fresh database and the per-database SQL a shared behaviour suite needs. It brings no server database's driver or container. | The Messaging workflow behaviour, the CommandReceipts behaviour and the CommandReceipts mapping suite on SQLite; every other suite through `TestSupport.EntityFrameworkCore`. |
| [`TestSupport.PostgreSql`](Support/PostgreSql/PostgreSqlFixture.cs) | Disposable PostgreSQL 18 container with a fresh database per call. | PostgreSQL provider suites. |
| [`TestSupport.SqlServer`](Support/SqlServer/SqlServerFixture.cs) | Disposable SQL Server 2022 container; each proof creates its own database in it. | SQL Server provider suites. |
| [`TestSupport.RabbitMq`](Support/RabbitMq/RabbitMqFixture.cs) | Disposable RabbitMQ broker. | RabbitMQ and delivery suites. |
| [`TestSupport.Kafka`](Support/Kafka/KafkaFixture.cs) | Disposable Kafka broker, with a private topic for each proof. | The Messaging delivery suite. |
| [`TestSupport.Processes`](Support/Processes/ChildHost.cs) | Linux child-process host with output capture, signals and kill; runs each executable from its own complete output. | Process and deployment suites. |
| [`Wholesale.TestSupport`](../samples/Wholesale/TestSupport/Wholesale.TestSupport.csproj) | The sample's hosts, logins and seeds for tests, and its SQL and wait helpers. | `Wholesale.Tests` and `Wholesale.IntegrationTests`. |

A family fixture that several of its suites use is its own project under the family's
`tests/Fixtures` (consumer code the tests use) or `tests/TestSupport`
([helpers](#test-support)). A data fixture belongs to one project, which copies it to its output. A
suite reads its own data fixtures from its output; a suite that references a fixture project
receives that project's copied data in its output too.

A suite that starts an executable through `ChildHost` imports
[`ChildHost.targets`](Support/Processes/ChildHost.targets) and marks that project's
`ProjectReference` with `ChildHost="true"`. The build copies the project's complete output to
`child-hosts/<assembly name>/` in the suite's output. ChildHost starts it there, after checking
that every asset its `deps.json` lists is present. The suite's own output belongs to the test
runner, whose framework references and package pruning can omit those assets; startup would then
depend on the installed shared framework patch. A suite starts its own test assembly in place.

## Suites

A test project's name selects its suite. Nx selects the projects by name pattern, builds
their dependencies and runs each with xUnit on Microsoft Testing Platform. See
[test suites and CI layers](../docs/adr/0039-test-suites-and-ci-layers.md) for the decision.

A family's suite is named by the rule
[One suite per package and database](#one-suite-per-package-and-database), for example
`TenancyPostgres.Tests` in `src/Gloaming.Tenancy/tests`. Its namespaces start with
`Gloaming.<Family>[.<Area>].<Suite>`, where the area includes the database. A Wholesale
suite uses `Wholesale.<Suite>` and `Gloaming.Samples.Wholesale.<Suite>`. The
[suite tests](../eng/repository/test-suites.test.ts) check both; root suites in this directory name no family. They also reject a Fast suite that
declares a fixture type more than once: xUnit creates one instance per assembly, class or
collection fixture declaration, so a class fixture of the assembly fixture's type starts a
second container.

| Suffix | Suite | Contents | Command | Runs in CI |
| --- | --- | --- | --- | --- |
| `.Tests` | Fast | Unit and in-process integration, with at most one shared disposable PostgreSQL container per project; no child processes. | `npm test` | Ready PRs when affected; every `main` push and the release PR. |
| `.IntegrationTests` | Library | Child processes, crash/restart, RabbitMQ, Kafka, SQL Server, timing races or runs longer than about 90 seconds. | `npm run test:integration` | Same as Fast. |
| `.SystemTests` | Wholesale system | Aspire, real OIDC and Chromium end to end. | `npm run test:app` | Same as Fast. |

The [PackageSmoke consumer](PackageSmoke/README.md) is not an Nx project; `npm run package`
builds it from packed archives on every validated head, and before a release publishes. Run one
project with `npm run nx -- run-many -t test -p Messaging.Tests`, and append `-- --list-tests` to
preview its xUnit cases.

The coordinator suite uses native EF/Npgsql model-only probes without opening a database.
Core identity, codec and history suites also need no running infrastructure. The reaction suites
save through SQLite, and once through PostgreSQL. Provider, adoption and process suites use the
real services required by their owning contracts. The other provider-neutral EF families run one
shared behaviour suite on each of the three databases; the
[database support table](../docs/compatibility.md#database-support) states what each proves.
See the [container and runtime prerequisites](../docs/development.md).

## Maintained suites

| Owner | Test projects | Obligation |
| --- | --- | --- |
| Evaluations | [Typed runner and workflow adopter](../src/Gloaming.Evaluations/tests/Evaluations.Tests/Evaluations.Tests.csproj) | Native workflows with/without agents, retained outputs, strict metrics, typed/native reports, selection/versions, fresh inputs, concurrency/budgets and cancellation cleanup. |
| Agents and Conversations | [Workflow runner](../src/Gloaming.Agents/tests/Agents.Tests/Agents.Tests.csproj), [native persistence](../src/Gloaming.Agents/tests/AgentsPostgres.Tests/AgentsPostgres.Tests.csproj), [SQLite](../src/Gloaming.Agents/tests/AgentsSqlite.Tests/AgentsSqlite.Tests.csproj), [SQL Server](../src/Gloaming.Agents/tests/AgentsSqlServer.IntegrationTests/AgentsSqlServer.IntegrationTests.csproj) | Native review reconstruction (without a provider service), exact checkpoint/history restoration, branches/isolation, native tool/reducer support, checkpoint/history byte budgets, atomic rollback, store writes without a transaction, the refusal of reads and writes after one ended underneath EF, append-only grants/guards, serialized writes, typed pending requests, failure and cancellation. |
| ActorIdentity | [Core](../src/Gloaming.ActorIdentity/tests/ActorIdentity.Tests/ActorIdentity.Tests.csproj), [HTTP](../src/Gloaming.ActorIdentity/tests/ActorIdentityAspNetCore.Tests/ActorIdentityAspNetCore.Tests.csproj) | Opaque identity/attribution and immutable establishment; effective native policy principal, schemes, challenges and anonymous paths. |
| Tenancy | [Core](../src/Gloaming.Tenancy/tests/Tenancy.Tests/Tenancy.Tests.csproj), [HTTP](../src/Gloaming.Tenancy/tests/TenancyAspNetCore.Tests/TenancyAspNetCore.Tests.csproj) | Tenantless/missing distinction and independent admission/order. |
| Tenant ownership and row security | [Model/write guards](../src/Gloaming.Tenancy/tests/TenancyEntityFrameworkCore.Tests/TenancyEntityFrameworkCore.Tests.csproj), [GUID/complex-value adopters](../src/Gloaming.Tenancy/tests/TenancyOwnershipPostgres.Tests/TenancyOwnershipPostgres.Tests.csproj), [RLS](../src/Gloaming.Tenancy/tests/TenancyPostgres.Tests/TenancyPostgres.Tests.csproj), [sample program](../src/Gloaming.Tenancy/tests/TenancyPostgres.IntegrationTests/TenancyPostgres.IntegrationTests.csproj), [SQLite](../src/Gloaming.Tenancy/tests/TenancySqlite.Tests/TenancySqlite.Tests.csproj), [SQL Server](../src/Gloaming.Tenancy/tests/TenancySqlServer.IntegrationTests/TenancySqlServer.IntegrationTests.csproj) | Supported/rejected mappings, inline/nested/optional and JSON values, stored-owner predicates, detached writes, native policy/grants/lifecycle, independent migrations and transactions, and the PersistenceDemo modules keeping their mappings and migrations in their own schemas, and its program running as written; row security in the one storage verification. |
| EntityFrameworkCore | [Save coordinator](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCore.Tests/EntityFrameworkCore.Tests.csproj), database behaviour on [PostgreSQL](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCorePostgres.Tests/EntityFrameworkCorePostgres.Tests.csproj), [SQLite](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCoreSqlite.Tests/EntityFrameworkCoreSqlite.Tests.csproj) and [SQL Server](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCoreSqlServer.IntegrationTests/EntityFrameworkCoreSqlServer.IntegrationTests.csproj), [`STRICT` tables on SQLite](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCoreStrictTablesSqlite.Tests/EntityFrameworkCoreStrictTablesSqlite.Tests.csproj) | Context/model selection, scoped execution, prepare/detect/validate ordering, idempotent installation, suppressed/nested saving, cancellation and failed-operation disposal, and on each database the coordinator's saves and the check of the caller's transaction; `UseSqliteStrictTables` and the mark of a mapping package: the refusal of a marked table in a context without the call, and migrations that keep a marked table `STRICT` and leave the application's own tables as EF writes them. No feature-family or sample dependency. |
| CommandReceipts | [Keys and results](../src/Gloaming.CommandReceipts/tests/CommandReceipts.Tests/CommandReceipts.Tests.csproj), [shared behaviour](../src/Gloaming.CommandReceipts/tests/Behaviour/CommandReceipts.Behaviour.csproj) on [PostgreSQL](../src/Gloaming.CommandReceipts/tests/CommandReceiptsPostgres.Tests/CommandReceiptsPostgres.Tests.csproj), [SQLite](../src/Gloaming.CommandReceipts/tests/CommandReceiptsSqlite.Tests/CommandReceiptsSqlite.Tests.csproj) and [SQL Server](../src/Gloaming.CommandReceipts/tests/CommandReceiptsSqlServer.IntegrationTests/CommandReceiptsSqlServer.IntegrationTests.csproj), the EF mappings of the [PostgreSQL](../src/Gloaming.CommandReceipts/tests/CommandReceiptsEntityFrameworkCorePostgres.Tests/CommandReceiptsEntityFrameworkCorePostgres.Tests.csproj), [SQLite](../src/Gloaming.CommandReceipts/tests/CommandReceiptsEntityFrameworkCoreSqlite.Tests/CommandReceiptsEntityFrameworkCoreSqlite.Tests.csproj) and [SQL Server](../src/Gloaming.CommandReceipts/tests/CommandReceiptsEntityFrameworkCoreSqlServer.IntegrationTests/CommandReceiptsEntityFrameworkCoreSqlServer.IntegrationTests.csproj) tables against the DDL text | One execution under concurrent attempts, exact replay, conflict, refusal of text outside the receipt text rule, rollback, owner removal, ordinal keys and ended or ambient transactions on each database; the key text rules, the PostgreSQL V1 lock vector and cancelled waiter, the PostgreSQL and SQL Server isolation rules, one SQL Server lock for every spelling of a table, each store's identifier rules, SQLite's deterministic deferred contention and stale-read failure, and an EF caller; the verification of each store's table, broken in every listed way, and its registration; and for each EF mapping, a migration that creates the same table as the DDL text, one that alters the table of an older release and keeps its rows, and the names that snapshots store. No Sales or Messaging dependency. |
| EventReactions | [Dispatcher](../src/Gloaming.EventReactions/tests/EventReactions.Tests/EventReactions.Tests.csproj), [the save transaction on PostgreSQL](../src/Gloaming.EventReactions/tests/EventReactionsPostgres.Tests/EventReactionsPostgres.Tests.csproj), [native EF saving](../src/Gloaming.EventReactions/tests/Behaviour) on [SQLite](../src/Gloaming.EventReactions/tests/EventReactionsSqlite.Tests/EventReactionsSqlite.Tests.csproj) | Ordered bounded capture, explicit source selection, plain-fact models, real EF save/rollback and refusal of a transaction that ended underneath EF; Wholesale owns reaction-created ownership/outbox validation. |
| Events | [Codec](../src/Gloaming.Events/tests/EventsSerialization.Tests/EventsSerialization.Tests.csproj), [history](../src/Gloaming.Events/tests/EventsHistory.Tests/EventsHistory.Tests.csproj) | Durable names/schema validation, forward decoding, upcasting and range integrity. |
| EventSourcing | [Aggregates and feed contract](../src/Gloaming.EventSourcing/tests/EventSourcing.Tests/EventSourcing.Tests.csproj), [PostgreSQL](../src/Gloaming.EventSourcing/tests/EventSourcingPostgres.Tests/EventSourcingPostgres.Tests.csproj), [SQLite, with registration and refusals](../src/Gloaming.EventSourcing/tests/EventSourcingSqlite.Tests/EventSourcingSqlite.Tests.csproj), [SQL Server](../src/Gloaming.EventSourcing/tests/EventSourcingSqlServer.IntegrationTests/EventSourcingSqlServer.IntegrationTests.csproj), [shared event store behaviour](../src/Gloaming.EventSourcing/tests/Behaviour/EventStore/EventSourcing.EventStoreBehaviour.csproj), [shared feed behaviour](../src/Gloaming.EventSourcing/tests/Behaviour/Feed/EventSourcing.FeedBehaviour.csproj) | Candidate bookkeeping, registration and refusals that depend on nothing the database does, append/state atomicity, payload admission, native concurrency, complete-key history/rebuild/regeneration, alternative consumer mappings, and the committed feed on PostgreSQL and SQLite: the canonical envelope, capture, bounded pages, projection turns and generation cutover in one shared suite, PostgreSQL transaction grouping, writer fencing and refusal of a reducer that replaces the turn's transaction, SQLite version-order capture and writer exclusion, and on PostgreSQL recovery after a writer's or a turn's session dies ([FeedRecoveryTests](../src/Gloaming.EventSourcing/tests/EventSourcingPostgres.Tests/FeedRecoveryTests.cs)). |
| Json | [Admission](../src/Gloaming.Json/tests/Json.Tests/Json.Tests.csproj) | Depth, owned copies, argument errors, repeated property names and the UTF-8 size budget at its boundary; each store suite checks its budget on its database. |
| Auditing | [Envelope](../src/Gloaming.Auditing/tests/Auditing.Tests/Auditing.Tests.csproj), [guard/transaction](../src/Gloaming.Auditing/tests/AuditingPostgres.Tests/AuditingPostgres.Tests.csproj), [SQLite](../src/Gloaming.Auditing/tests/AuditingSqlite.Tests/AuditingSqlite.Tests.csproj), [SQL Server](../src/Gloaming.Auditing/tests/AuditingSqlServer.IntegrationTests/AuditingSqlServer.IntegrationTests.csproj) | Explicit trusted attribution, owned JSON, details admission, context/transaction association and native rollback. Business audit selection remains consumer policy. |
| StorageVerification | [Several verifications in one call, with SQLite as the database](../src/Gloaming.StorageVerification/tests/StorageVerificationSqlite.Tests/StorageVerificationSqlite.Tests.csproj) | One exception that lists every difference, the returned names, and a verification that can't run; the one call over registered storage: a store key with nothing registered, equal names, and the order of the report. The table comparison on each database is proved in the Messaging suites, by `TableVerificationBehaviour` in the shared storage behaviour, on the tables that Gloaming ships, and what each Messaging registration records by `RegisteredStorageBehaviour` beside it; the CommandReceipts suites prove that their tables use the comparison and that their registration records them. |
| Messaging delivery | [Core](../src/Gloaming.Messaging/tests/Messaging.Tests/Messaging.Tests.csproj), [shared storage behaviour](../src/Gloaming.Messaging/tests/Behaviour/Storage/Messaging.StorageBehaviour.csproj) on [PostgreSQL](../src/Gloaming.Messaging/tests/MessagingPostgres.Tests/MessagingPostgres.Tests.csproj) with plain Npgsql and an EF context, the EF mappings of the [PostgreSQL](../src/Gloaming.Messaging/tests/MessagingEntityFrameworkCorePostgres.Tests/MessagingEntityFrameworkCorePostgres.Tests.csproj), [SQL Server](../src/Gloaming.Messaging/tests/MessagingEntityFrameworkCoreSqlServer.IntegrationTests/MessagingEntityFrameworkCoreSqlServer.IntegrationTests.csproj) and [SQLite](../src/Gloaming.Messaging/tests/MessagingEntityFrameworkCoreSqlite.Tests/MessagingEntityFrameworkCoreSqlite.Tests.csproj) tables against the DDL text, [SQL Server](../src/Gloaming.Messaging/tests/MessagingSqlServer.IntegrationTests/MessagingSqlServer.IntegrationTests.csproj) with plain SqlClient and an EF context, [SQLite](../src/Gloaming.Messaging/tests/MessagingSqlite.Tests/MessagingSqlite.Tests.csproj) with plain Microsoft.Data.Sqlite and an EF context, [outbox](../src/Gloaming.Messaging/tests/MessagingOutboxPostgres.IntegrationTests/MessagingOutboxPostgres.IntegrationTests.csproj), [inbox](../src/Gloaming.Messaging/tests/MessagingInboxPostgres.IntegrationTests/MessagingInboxPostgres.IntegrationTests.csproj), [envelope mapping of the RabbitMQ and Kafka packages](../src/Gloaming.Messaging/tests/MessagingEnvelope.Tests/MessagingEnvelope.Tests.csproj), [RabbitMQ](../src/Gloaming.Messaging/tests/MessagingRabbitMQ.IntegrationTests/MessagingRabbitMQ.IntegrationTests.csproj), [delivery adoption/process](../src/Gloaming.Messaging/tests/MessagingDelivery.IntegrationTests/MessagingDelivery.IntegrationTests.csproj) | Retained identities, the same outbox and inbox behaviours with and without EF on PostgreSQL, SQL Server and SQLite, claim/fencing or row-lock/savepoint protocols, SQLite's single writer, accounting, retention, authority, one envelope mapping behaviour on both brokers without a broker, native session recovery, real process-death/shutdown behavior and in-process telemetry. |
| Due and recurring work | Due intents, contribution sets and recurrence in the [shared behaviour](../src/Gloaming.Messaging/tests/Behaviour/Storage/Messaging.StorageBehaviour.csproj) on [plain Npgsql, with PostgreSQL's own rules, competing planners and EF callers](../src/Gloaming.Messaging/tests/MessagingPostgres.Tests/MessagingPostgres.Tests.csproj) and [plain Microsoft.Data.Sqlite, with an EF caller](../src/Gloaming.Messaging/tests/MessagingSqlite.Tests/MessagingSqlite.Tests.csproj), [the planner and calendars](../src/Gloaming.Messaging/tests/Messaging.Tests/Messaging.Tests.csproj) | Release into the outbox in due order, locked suppression, one completion or timeout notice, rollback and races; the release plan, row security and isolation; stable generation identity, forward bounded planning and progress that commits with its occurrences. |
| Continuations | [Shared turns on PostgreSQL, SQL Server and SQLite](../src/Gloaming.Messaging/tests/Behaviour/Workflow/Messaging.WorkflowBehaviour.csproj), [definitions](../src/Gloaming.Messaging/tests/Messaging.Tests/Messaging.Tests.csproj), [registration and refusals](../src/Gloaming.Messaging/tests/MessagingSqlite.Tests/MessagingSqlite.Tests.csproj) without a server, [deployments](../src/Gloaming.Messaging/tests/MessagingWorkflowDeployment.IntegrationTests/MessagingWorkflowDeployment.IntegrationTests.csproj) | Saved-continuation selection, retained input/state, duplicate outcomes, competing starts, replies and signals, atomic next requests, ordinal key lookups, and on PostgreSQL continuation of stored rows by fresh providers and one turn killed in a child process before commit. |
| Cross-family composition | [Native DI](ContextComposition.Tests/ContextComposition.Tests.csproj), [architecture](Architecture.Tests/Architecture.Tests.csproj), [registered storage](StorageComposition.IntegrationTests/StorageComposition.IntegrationTests.csproj) on PostgreSQL, SQL Server and SQLite | One verification of an outbox and receipts registered under one key, on PostgreSQL also of an outbox and tenant row security, and one exception for a difference in each; the documented actor and tenant composition recipe; a save guard that its registration alone installs under scoped, pooled and factory contexts; deliberate library dependency boundaries, module Contracts, consumer composition and documented positional record parameters. |
| Wholesale | [In process](../samples/Wholesale/Tests/Wholesale.Tests.csproj), [processes and broker](../samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj), [runtime/browser](../samples/Wholesale/SystemTests/Wholesale.SystemTests.csproj) | Actual Access/Sales/Inventory authorization, domain decisions, transactions, migrations, historical events and durable handoffs; Aspire/OIDC/HTTPS/readiness with native processes and browser. |

[CI](../docs/development.md#ci) runs the suites a pull request affects, the Fast, Library and
Wholesale suites in full on `main` and the release PR, and PackageSmoke on every validated head.
The [development guide](../docs/development.md) documents native
local/container prerequisites.

## Test rules

Cite a rule by its name. Review enforces each one unless its **Check** says otherwise. Some older
suites predate a rule; new and moved ones follow it.

### One suite per package and database

Write one suite for each package, or area of a package, and database, named
`<Family>[<Area>][<Database>].<Suite>`. A suite that starts a database names it, so that the name
shows what the suite needs to run. Suites that prove processes or cross families are named for what
they prove instead. The [suites table](#suites) says which suffix a suite gets.

### One proof per guarantee

Each guarantee has one proof, at the lowest level that can fail for the stated reason. A second
proof of the same guarantee costs time on every run and finds nothing new. Add a provider,
process, browser or package case only when that boundary can fail in its own way.

### Shared test bodies

A guarantee that holds on several databases has one shared test body, which each database's suite
runs. Copies in each suite drift apart. The shared body never asks which database it runs on,
because a body that branches proves a different contract on each one; asking for an ability is
the same question. Where databases differ, the harness supplies a value or a step that every run
uses, or the case belongs to that database's own suite.

Write the body as an abstract `<Subject>Behaviour` class in the family's `tests/Behaviour`. In each
database's suite, derive these classes in one file, `Behaviour.cs`, which is an exception to
[one type per file](../docs/conventions/dotnet.md#one-type-per-file). `Behaviour.cs` holds no test. A
derived class with tests of its own is declared in a file of its own, and may keep them in part
files named after it.

Some guarantees still have a copy per database.

### Test support

Keep a family's helpers in its `tests/TestSupport`, and no tests, so that the name has one meaning.
Helpers that only the shared test bodies and their deriving suites use sit beside the bodies in
`tests/Behaviour`. Put the container fixture of a database or broker in [`tests/Support`](Support/),
where every family can use it.

### Fixtures and harnesses

Declare the container fixture that a suite's tests share in `AssemblyInfo.cs`, so that a reader finds
in one place what the suite starts. Where the package under test writes through EF, take the
databases from [`TestDatabase`](Support/EntityFrameworkCoreSqlite/TestDatabase.cs). Where it writes
with SQL, write one harness for each database, named `<Database>Harness`.

### Assert the type and the state

Where a caller acts differently on a condition, the exception
[carries a reason enum](../docs/conventions/dotnet.md#exception-reasons) and the test asserts it.
Otherwise a test asserts the exception's type and the state left behind. It never asserts the
wording of a message, which may change at any time. A test may assert that a message contains the
name its reader must act on, such as a service, setting, method or table, and that it contains no
payload. Where another refusal of the same type could hide the one under test, arrange the case so
that only the one under test refuses, or assert a state that only it leaves.

### Test method names

A test method is named `{Subject}_{Scenario}_{ExpectedResult}`, each block in PascalCase, so that a
list of failed tests or a diff says what broke without opening the test.

- The subject is the member, type or behaviour the guarantee is about. It is not tied to a method
  name and does not repeat the test class name. Where the class already names it, the subject is
  the narrower thing the test is about, such as a key, a value or an input.
- The scenario is always present. Where there is no special condition, it names the ordinary case.
- The expected result states the observable outcome.

In a theory, the blocks name what all cases share and the cases carry the variation. Where the
cases have different outcomes, the expected result states the rule they share.

| Test | Sentence name | Name under the rule |
| --- | --- | --- |
| [Unit](../src/Gloaming.Json/tests/Json.Tests/AdmissionTests.cs) | `AdmissionCopiesTheValueOnce` | `Value_OnAdmission_IsCopiedOnce` |
| [Storage guarantee, a theory on several databases](../src/Gloaming.CommandReceipts/tests/Behaviour/ReceiptBehaviour.cs) | `RollingBackLeavesTheKeyUnclaimed` | `Key_AfterRollback_StaysUnclaimed` |
| [Architecture, the ordinary case](Architecture.Tests/PackageDependencyTests.cs) | `NoPackageDependsOnDapper` | `Dapper_InAnyPackage_IsNotADependency` |

Test class and file names are outside this rule. **Check:** the test
[`every test method is named {Subject}_{Scenario}_{ExpectedResult}`](../eng/repository/test-names.test.ts)
checks the three blocks and their PascalCase; review checks what the blocks say.

## Test boundaries

| Level | Failure it should catch | Examples |
| --- | --- | --- |
| Unit and library contract | A rule, public return value or retained payload changes. | [Actor establishment](../src/Gloaming.ActorIdentity/tests/ActorIdentity.Tests/AccessorTests.cs), [event history](../src/Gloaming.Events/tests/EventsHistory.Tests/HistoryTests.cs). |
| Application | Families fail when composed in one application, or a consuming module makes the wrong business decision or enforces the wrong authority. | [Wholesale tests](../samples/Wholesale/IntegrationTests/README.md), each naming the families it composes or the sample policy it protects. |
| Provider integration | Native mappings, transaction boundaries, credentials or delivery behavior break. | [Inbox processing](../src/Gloaming.Messaging/tests/MessagingInboxPostgres.IntegrationTests/ProcessingTests.cs), [reaction saving](../src/Gloaming.EventReactions/tests/Behaviour/SaveBehaviour.cs). |
| System/runtime | The host cannot establish the intended graph, provision it, expose health or recover across a process boundary. | [Wholesale runtime](../samples/Wholesale/SystemTests/RuntimeTests.cs). |
| Browser end to end | The real provider, origin, cookies, admission or protected action fail together. | [Wholesale Chromium journeys](../samples/Wholesale/SystemTests/BrowserTests.cs). |
| Package adoption | A package is missing or has another version, its dependencies do not restore, or a consumer outside the repository does not compile against it. | [PackageSmoke](PackageSmoke/README.md). |

Use literal consumer payloads and migration inputs with independently stated expected outcomes.
Test the configured Gloaming or application behavior when it depends on a framework.
Architecture checks enforce the module and package dependency boundaries. They read each
shipping package's project file in place and check its compiled references, so a new package
fails until it has a reviewed row in the
[package dependency table](Architecture.Tests/PackageDependencyTests.cs). Its boundary rows
name the families, optional packages and third-party dependencies that each package's closure
must exclude, so a change to a project file and its row together still fails a named intent.
Every package not named for a vendor (`.Postgres`, `.SqlServer`, `.Sqlite`, `.RabbitMQ`, `.Kafka`) also
keeps the named database drivers, EF providers and broker clients (`Npgsql`,
`Microsoft.Data.SqlClient`, `Microsoft.Data.Sqlite`, the SQL Server and SQLite EF providers,
`RabbitMQ` and `Confluent`) out of its closure.
`Gloaming.Json`, `Gloaming.Messaging.RabbitMQ` and `Gloaming.Messaging.Kafka` also have an allowlist
of compiled references, which catches a dependency that arrives transitively or through a declared project.
Use executable adoption tests to verify a fixture's behavior.

The [development guide](../docs/development.md#package-candidates-and-smoke) describes `npm run package`,
which packs the candidates with the SDK and builds the [PackageSmoke consumer](PackageSmoke/README.md)
from them. The Delivery suite proves the
[Kafka recipe](../modular-monolith-patterns/references/kafka.md)'s adapters against a real broker.

## Reports

A run of an Nx `test` target writes a TRX and a Markdown report named for the project, such as
`Json.Tests.trx` and `Json.Tests.md` ([`nx.json`](../nx.json)). They go to the project's
`TestResults/` directory, which Git ignores, and the next run replaces them. To keep a suite's
reports elsewhere, set `CI_REPORTS_DIR` to an absolute path, such as one under the ignored
`.artifacts/`, before the suite command: they go to a directory named for the suite (`fast/`,
`library/`, `system/`), with the Wholesale runtime diagnostics in `system/`. For a single
project's Nx run, append `--results-directory=<absolute-path>`; for Wholesale runtime diagnostics,
also set `WHOLESALE_RUNTIME_RESULTS` to the same path. An Nx run already names the report files, so
it refuses a `--report-xunit-trx-filename` or `--report-xunit-markdown-filename` of your own. A
direct `dotnet test` writes reports only with `--report-xunit-trx --report-xunit-markdown`, under
names made of the user, host and time, into `TestResults/` of the current directory, and a later run
adds files.

CI keeps each job's `CI_REPORTS_DIR` as a run artifact for seven days, in the run's
**Artifacts** section: `reports-test-…`, `reports-integration-…` and `reports-app-…`. The
Wholesale artifact also holds the browser startup milestones, AppHost diagnostics and Playwright
traces.

## Repository tooling

The tests in [`eng/repository`](../eng/repository/README.md) check suite membership and naming,
test method names, fixture declarations, the changelog exclusions, image pins and the accepted
package set. They run without .NET builds or containers. They do not replace native restore/build,
package README rendering, provider/runtime proofs or independent code/architecture review.
