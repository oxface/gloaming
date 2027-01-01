# Proof ownership

Library tests live beside their owning family in `src/Gloaming.*/tests`. Root `tests/` covers
cross-family composition and repository architecture and owns the shared test support
projects in [`tests/Support`](Support/). Wholesale owns its application and runtime suites.
The solution includes every native test project. Fixtures are test-owned consumer code; only
the workflow deployment fixture runs as a process. Proofs follow the
[pre-1.0 stored-data rule](../docs/conventions/repository.md#validation-and-compatibility).

Suites share code through `ProjectReference` rather than by compiling another project's
source files. Shared test code lives in ordinary non-packable class libraries; their names
do not start with `Gloaming.`, the prefix that makes a project under `src/` a package. A family's
own are its `tests/Behaviour` ([shared test bodies](STRATEGY.md#shared-test-bodies)),
`tests/TestSupport` ([helpers](#test-support)) and `tests/Fixtures`, consumer code that the tests
use. The other shared projects, with what uses them:

| Project | Contents | Consumers |
| --- | --- | --- |
| [`TestSupport.EntityFrameworkCore`](Support/EntityFrameworkCore/) | The PostgreSQL and SQL Server implementations of `TestDatabase`; it references the SQLite project below. | Shared behaviour suites and the database suites that derive them. |
| [`TestSupport.EntityFrameworkCoreSqlite`](Support/EntityFrameworkCoreSqlite/TestDatabase.cs) | `TestDatabase` and its SQLite implementation: an EF provider, a fresh database and the per-database SQL a shared behaviour suite needs. It brings no server database's driver or container. Also Microsoft.Data.Sqlite's part of the failing connection and session. | The Messaging workflow and mapping behaviour, the CommandReceipts behaviour, the EventReactions suite, the SQLite suites of Messaging and of CommandReceipts, and the SQLite suite of StorageVerification; every other suite through `TestSupport.EntityFrameworkCore`. |
| [`TestSupport.AdoNet`](Support/AdoNet/) | A connection without a server whose driver calls fail on demand, a session whose chosen statement fails, a limit on how long a cancelled call may take to end, and a reading of every row of a table. It brings no driver and no EF. | The Messaging storage behaviour, `TestSupport.EntityFrameworkCoreSqlite`, `TestSupport.PostgreSql` and `TestSupport.SqlServer`. |
| [`TestSupport.PostgreSql`](Support/PostgreSql/PostgreSqlFixture.cs) | Disposable PostgreSQL 18 container with a fresh database per call. Also Npgsql's part of the failing connection and session. | PostgreSQL provider suites, the Messaging delivery and workflow deployment suites, the composition suites, `TestSupport.EntityFrameworkCore` and `Wholesale.TestSupport`. |
| [`TestSupport.SqlServer`](Support/SqlServer/SqlServerFixture.cs) | Disposable SQL Server 2022 container; each proof creates its own database in it. Also SqlClient's part of the failing connection. | SQL Server provider suites, the StorageVerification suite that runs SQL Server's statements without a server, and `TestSupport.EntityFrameworkCore`. |
| [`TestSupport.RabbitMq`](Support/RabbitMq/RabbitMqFixture.cs) | Disposable RabbitMQ broker. | The Messaging RabbitMQ and delivery suites and `Wholesale.IntegrationTests`. |
| [`TestSupport.Kafka`](Support/Kafka/KafkaFixture.cs) | Disposable Kafka broker, with a private topic for each proof. | The Messaging delivery suite. |
| [`TestSupport.Processes`](Support/Processes/ChildHost.cs) | Linux child-process host with output capture, signals and kill; runs each executable from its own complete output. | The Messaging delivery and workflow deployment suites, the Tenancy sample program suite and `Wholesale.IntegrationTests`. |
| [`Wholesale.TestSupport`](../samples/Wholesale/TestSupport/Wholesale.TestSupport.csproj) | The sample's hosts, logins and seeds for tests, and its SQL and wait helpers. | `Wholesale.Tests` and `Wholesale.IntegrationTests`. |

A family fixture that several of its suites use is its own project under the family's
`tests/Fixtures` or `tests/TestSupport`. A data fixture belongs to one project, which copies it to
its output. A suite reads its own data fixtures from its output; a suite that references a fixture
project receives that project's copied data in its output too.

A suite that starts an executable through `ChildHost` imports
[`ChildHost.targets`](Support/Processes/ChildHost.targets) and marks that project's
`ProjectReference` with `ChildHost="true"`. The build copies the project's complete output to
`child-hosts/<assembly name>/` in the suite's output. ChildHost starts it there, after checking
that every asset its `deps.json` lists is present. The suite's own output belongs to the test
runner, whose framework references and package pruning can omit those assets; startup would then
depend on the installed shared framework patch. A suite starts its own test assembly in place.

## Suites

A test project's name selects its suite. The suite commands find the built test assemblies by name
pattern and run each with xUnit on Microsoft Testing Platform. The test strategy says
[which suffix a suite gets](STRATEGY.md#suite-suffixes),
[how it is named](STRATEGY.md#one-suite-per-package-and-database) and
[when it runs](STRATEGY.md#when-they-run), and
[test suites and CI layers](../docs/adr/0039-test-suites-and-ci-layers.md) records the decision.

The [PackageSmoke consumer](PackageSmoke/README.md) is not a test project; `npm run package` [packs
the libraries and builds it](../docs/development.md#package-candidates-and-smoke). Build and run one
project with `dotnet test --project <path to its .csproj>`, and append `--list-tests` to preview its
xUnit cases.

The coordinator suite uses native EF/Npgsql model-only probes without opening a database.
Core identity, codec and history suites also need no running infrastructure. The reaction suites
save through SQLite only. Provider, adoption and process suites use the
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
| EntityFrameworkCore | [Save coordinator](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCore.Tests/EntityFrameworkCore.Tests.csproj), database behaviour on [PostgreSQL](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCorePostgres.Tests/EntityFrameworkCorePostgres.Tests.csproj), [SQLite](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCoreSqlite.Tests/EntityFrameworkCoreSqlite.Tests.csproj) and [SQL Server](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCoreSqlServer.IntegrationTests/EntityFrameworkCoreSqlServer.IntegrationTests.csproj), [`STRICT` tables on SQLite](../src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCoreStrictTablesSqlite.Tests/EntityFrameworkCoreStrictTablesSqlite.Tests.csproj) | Context/model selection, scoped execution, prepare/detect/validate ordering, idempotent installation, suppressed/nested saving, cancellation and failed-operation disposal, and on each database the coordinator's saves, the check of the caller's transaction and the refusal to join one that has ended; on SQLite the join of another context to it and the other refusals of a join; `UseSqliteStrictTables` and the mark of a mapping package: the refusal of a marked table in a context without the call, and migrations that keep a marked table `STRICT` and leave the application's own tables as EF writes them. No feature-family or sample dependency. |
| CommandReceipts | [Keys and results](../src/Gloaming.CommandReceipts/tests/CommandReceipts.Tests/CommandReceipts.Tests.csproj), [shared behaviour](../src/Gloaming.CommandReceipts/tests/Behaviour/CommandReceipts.Behaviour.csproj) on [PostgreSQL](../src/Gloaming.CommandReceipts/tests/CommandReceiptsPostgres.Tests/CommandReceiptsPostgres.Tests.csproj), [SQLite](../src/Gloaming.CommandReceipts/tests/CommandReceiptsSqlite.Tests/CommandReceiptsSqlite.Tests.csproj) and [SQL Server](../src/Gloaming.CommandReceipts/tests/CommandReceiptsSqlServer.IntegrationTests/CommandReceiptsSqlServer.IntegrationTests.csproj), each with the EF mapping of its table against the DDL text | One execution under concurrent attempts, exact replay, conflict, refusal of text outside the receipt text rule, rollback, owner removal, ordinal keys, ended or ambient transactions and a cancelled call on each database; the key text rules, the PostgreSQL V1 lock vector, the PostgreSQL and SQL Server isolation rules, one SQL Server lock for every spelling of a table, each store's identifier rules, SQLite's deterministic deferred contention and stale-read failure, and an EF caller; the verification of each store's table, broken in every listed way, and its registration; and for each EF mapping, a migration that creates the same table as the DDL text, one that alters the table of an older release and keeps its rows, and the names that snapshots store. No Sales or Messaging dependency. |
| EventReactions | [Dispatcher](../src/Gloaming.EventReactions/tests/EventReactions.Tests/EventReactions.Tests.csproj), [native EF saving on SQLite](../src/Gloaming.EventReactions/tests/EventReactionsSqlite.Tests/EventReactionsSqlite.Tests.csproj) | Ordered bounded capture, explicit source selection, plain-event models, real EF save/rollback and refusal of a transaction that ended underneath EF; Wholesale owns reaction-created ownership/outbox validation. |
| Events | [Codec](../src/Gloaming.Events/tests/EventsSerialization.Tests/EventsSerialization.Tests.csproj), [history](../src/Gloaming.Events/tests/EventsHistory.Tests/EventsHistory.Tests.csproj) | Durable names/schema validation, forward decoding, upcasting and range integrity. |
| EventSourcing | [Aggregates and feed contract](../src/Gloaming.EventSourcing/tests/EventSourcing.Tests/EventSourcing.Tests.csproj), [PostgreSQL](../src/Gloaming.EventSourcing/tests/EventSourcingPostgres.Tests/EventSourcingPostgres.Tests.csproj), [SQLite, with registration and refusals](../src/Gloaming.EventSourcing/tests/EventSourcingSqlite.Tests/EventSourcingSqlite.Tests.csproj), [SQL Server](../src/Gloaming.EventSourcing/tests/EventSourcingSqlServer.IntegrationTests/EventSourcingSqlServer.IntegrationTests.csproj), [shared event store behaviour](../src/Gloaming.EventSourcing/tests/Behaviour/EventStore/EventSourcing.EventStoreBehaviour.csproj), [shared feed behaviour](../src/Gloaming.EventSourcing/tests/Behaviour/Feed/EventSourcing.FeedBehaviour.csproj) | Candidate bookkeeping, registration and refusals that depend on nothing the database does, append/state atomicity, payload admission, native concurrency, complete-key history/rebuild/regeneration, alternative consumer mappings, and the committed feed on PostgreSQL and SQLite: the canonical envelope, capture, bounded pages, projection turns and generation cutover in one shared suite, PostgreSQL transaction grouping, writer fencing and refusal of a reducer that replaces the turn's transaction, SQLite version-order capture and writer exclusion, and on PostgreSQL recovery after a writer's or a turn's session dies ([FeedRecoveryTests](../src/Gloaming.EventSourcing/tests/EventSourcingPostgres.Tests/FeedRecoveryTests.cs)). |
| Json | [Admission](../src/Gloaming.Json/tests/Json.Tests/Json.Tests.csproj) | Depth, owned copies, argument errors, repeated property names and the UTF-8 size budget at its boundary; each store suite checks its budget on its database. |
| AdoNet | [Helpers without a database](../src/Gloaming.AdoNet/tests/AdoNet.Tests/AdoNet.Tests.csproj) | Which failures each translator reports as the caller's cancellation, reading every row and disposing the reader without losing a read failure, checks on the caller's transaction, identifier limits, PostgreSQL default names and explicit SQL Server constraint names. |
| Auditing | [Envelope](../src/Gloaming.Auditing/tests/Auditing.Tests/Auditing.Tests.csproj), [guard/transaction](../src/Gloaming.Auditing/tests/AuditingPostgres.Tests/AuditingPostgres.Tests.csproj), [SQLite](../src/Gloaming.Auditing/tests/AuditingSqlite.Tests/AuditingSqlite.Tests.csproj), [SQL Server](../src/Gloaming.Auditing/tests/AuditingSqlServer.IntegrationTests/AuditingSqlServer.IntegrationTests.csproj) | Explicit trusted attribution, owned JSON, details admission, context/transaction association and native rollback. Business audit selection remains consumer policy. |
| StorageVerification | [Several verifications in one call, with SQLite as the database](../src/Gloaming.StorageVerification/tests/StorageVerificationSqlite.Tests/StorageVerificationSqlite.Tests.csproj), [SQL Server's statements and texts, without a server](../src/Gloaming.StorageVerification/tests/StorageVerificationSqlServer.Tests/StorageVerificationSqlServer.Tests.csproj) | One exception that lists every difference, the returned names, and a verification that can't run; a cancelled driver call reported as the caller's cancellation, and the column names found in the text of a SQL Server check or index filter; the one call over registered storage: a store key with nothing registered, equal names, and the order of the report. The table comparison on each database is proved in the Messaging suites, by the classes that derive `TableVerificationSuite` in the shared storage behaviour, on the tables that Gloaming ships, and what each Messaging registration records by `RegisteredStorageBehaviour` beside it; the CommandReceipts suites prove that their tables use the comparison and that their registration records them. |
| Messaging delivery | [Core](../src/Gloaming.Messaging/tests/Messaging.Tests/Messaging.Tests.csproj), [shared storage behaviour](../src/Gloaming.Messaging/tests/Behaviour/Storage/Messaging.StorageBehaviour.csproj) on [PostgreSQL](../src/Gloaming.Messaging/tests/MessagingPostgres.Tests/MessagingPostgres.Tests.csproj) with plain Npgsql and, for what the caller brings, an EF context and the Dapper sample, with the [EF mappings of its tables against the DDL text](../src/Gloaming.Messaging/tests/Behaviour/Mapping/Messaging.MappingBehaviour.csproj), [SQL Server](../src/Gloaming.Messaging/tests/MessagingSqlServer.IntegrationTests/MessagingSqlServer.IntegrationTests.csproj) with plain SqlClient and, for what the caller brings, an EF context, and with its EF mapping against the DDL text, [SQLite](../src/Gloaming.Messaging/tests/MessagingSqlite.Tests/MessagingSqlite.Tests.csproj) with plain Microsoft.Data.Sqlite and, for what the caller brings, an EF context, and with the same EF mappings, [outbox](../src/Gloaming.Messaging/tests/MessagingOutboxPostgres.Tests/MessagingOutboxPostgres.Tests.csproj), [inbox](../src/Gloaming.Messaging/tests/MessagingInboxPostgres.Tests/MessagingInboxPostgres.Tests.csproj), [envelope mapping of the RabbitMQ and Kafka packages and what a RabbitMQ session reports after a cancellation](../src/Gloaming.Messaging/tests/MessagingEnvelope.Tests/MessagingEnvelope.Tests.csproj), what an EF inbox handler tracks in the [behaviour with a consumer's EF model](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfInboxHandlerBehaviour.cs), beside the workflows, on all three databases, [RabbitMQ](../src/Gloaming.Messaging/tests/MessagingRabbitMQ.IntegrationTests/MessagingRabbitMQ.IntegrationTests.csproj), [delivery adoption/process](../src/Gloaming.Messaging/tests/MessagingDelivery.IntegrationTests/MessagingDelivery.IntegrationTests.csproj), the hosted retention workers [without a database](../src/Gloaming.Messaging/tests/Messaging.Tests/RetentionWorkerTests.cs) and in [bodies beside the workflows](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfRetentionBehaviour.cs) on all three databases | Retained identities, the same outbox and inbox behaviours on PostgreSQL, SQL Server and SQLite, and the same outcome for a caller with and without EF, claim/fencing or row-lock/savepoint protocols, SQLite's single writer, accounting, retention, authority, one envelope mapping behaviour on both brokers without a broker, native session recovery, real process-death/shutdown behavior and in-process telemetry; for the retention workers, rounds and cutoffs, and deletion beside other hosts and the processing of the same table. |
| Due and recurring work | Due intents, contribution sets and recurrence in the [shared behaviour](../src/Gloaming.Messaging/tests/Behaviour/Storage/Messaging.StorageBehaviour.csproj) on [plain Npgsql, with PostgreSQL's own rules and EF callers](../src/Gloaming.Messaging/tests/MessagingPostgres.Tests/MessagingPostgres.Tests.csproj), [plain Microsoft.Data.Sqlite, with an EF caller](../src/Gloaming.Messaging/tests/MessagingSqlite.Tests/MessagingSqlite.Tests.csproj) and [plain SqlClient, with SQL Server's locks and plans](../src/Gloaming.Messaging/tests/MessagingSqlServer.IntegrationTests/MessagingSqlServer.IntegrationTests.csproj), a failed save beside them in [bodies beside the workflows](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfSchedulingSuite.cs) on each, [the planner and calendars](../src/Gloaming.Messaging/tests/Messaging.Tests/Messaging.Tests.csproj), the hosted [due-intent](../src/Gloaming.Messaging/tests/Messaging.Tests/DueIntentWorkerTests.cs) and [recurring-intent](../src/Gloaming.Messaging/tests/Messaging.Tests/RecurringIntentWorkerTests.cs) workers without a database, and in bodies beside the workflows on all three databases ([due intents](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfDueIntentBehaviour.cs), [recurrence](../src/Gloaming.Messaging/tests/Behaviour/Workflow/EfRecurrenceBehaviour.cs)) | Release into the outbox in due order, locked suppression, one completion or timeout notice, rollback and races; the release plan, row security and isolation; stable generation identity, forward bounded planning and progress that commits with its occurrences; for the hosted workers, rounds, and two hosts and planning beside releasing over one backlog. |
| Continuations | [Shared turns on PostgreSQL, SQL Server and SQLite](../src/Gloaming.Messaging/tests/Behaviour/Workflow/Messaging.WorkflowBehaviour.csproj), [definitions](../src/Gloaming.Messaging/tests/Messaging.Tests/Messaging.Tests.csproj), [registration and refusals](../src/Gloaming.Messaging/tests/MessagingSqlite.Tests/MessagingSqlite.Tests.csproj) without a server, [deployments](../src/Gloaming.Messaging/tests/MessagingWorkflowDeployment.IntegrationTests/MessagingWorkflowDeployment.IntegrationTests.csproj) | Saved-continuation selection, retained input/state, duplicate outcomes, competing starts, replies and signals, atomic next requests, ordinal key lookups, and on PostgreSQL continuation of stored rows by fresh providers and one turn killed in a child process before commit. |
| Cross-family composition | [Native DI](ContextComposition.Tests/ContextComposition.Tests.csproj), [architecture](Architecture.Tests/Architecture.Tests.csproj), [registered storage](StorageComposition.Tests/StorageComposition.Tests.csproj) on SQLite and PostgreSQL | On SQLite one verification of an outbox and receipts registered under one key, on PostgreSQL one of an outbox and tenant row security, and one exception for a difference in each; the documented actor and tenant composition recipe; a save guard that its registration alone installs under scoped, pooled and factory contexts; deliberate library dependency boundaries, module Contracts, consumer composition and documented positional record parameters; on PostgreSQL the keys of agent history, checkpoints, transcript entries, conversation heads and audit entries under a row security policy ([TenantRecordKeyTests](ContextComposition.Tests/TenantRecordKeyTests.cs)); no two packages declare a non-public top-level static class of the same name ([SharedHelperTests](Architecture.Tests/SharedHelperTests.cs)). In every package, [TranslatedCallTests](Architecture.Tests/TranslatedCallTests.cs) rejects a driver call passed directly to `AwaitAndTranslateAsync` and checks that calls starting work for `DatabaseCancellation` or `DriverCallCancellation` use an async method that an override cannot replace. |
| Wholesale | [In process](../samples/Wholesale/Tests/Wholesale.Tests.csproj), [processes and broker](../samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj), [runtime/browser](../samples/Wholesale/SystemTests/Wholesale.SystemTests.csproj) | Actual Access/Sales/Inventory authorization, domain decisions, transactions, migrations, historical events and durable handoffs; Aspire/OIDC/HTTPS/readiness with native processes and browser. |

The [development guide](../docs/development.md) documents native
local/container prerequisites.

## Test rules

The [test strategy](STRATEGY.md) says which test to write and where it goes. These rules say how to
write it. Cite a rule by its name. Review enforces each one unless its **Check** says otherwise.
This page records no exception to a rule: code that breaks a rule is a defect, and either the code
is repaired or the rule is corrected.

### Test support

Keep a family's helpers in its `tests/TestSupport`, and no tests, so that the name has one meaning.
Helpers for one database that several suites share go in `tests/<Database>TestSupport`, such as
Messaging's `tests/PostgresTestSupport`, so that they don't bring its driver to a suite on another
database. Helpers that only the shared test bodies and their deriving suites use sit beside the
bodies in `tests/Behaviour`.

Put the container fixture of a database or broker in [`tests/Support`](Support/), where every family
can use it. A test that stops or blocks a container must not disturb the suite's other tests: it
runs alone, or it uses a second container that only such tests use. The fixture of that second
container stays in the suite, such as the RabbitMQ suite's `RecoveryBrokerFixture`.

### Fixtures and harnesses

Declare the container fixture that a suite's tests share in `AssemblyInfo.cs`, so that a reader finds
in one place what the suite starts.

Shared test bodies for a package that writes through EF take their databases from
[`TestDatabase`](Support/EntityFrameworkCoreSqlite/TestDatabase.cs). A test for one database alone
may also take its database straight from that database's container fixture.

For a package that writes with SQL, write a harness for each database. Its name says what sets it
apart:

- `<Database>Harness` where the database alone does, such as `PostgresHarness`.
- `<Database><Subject>Harness` for one part of the family, such as `PostgresFeedHarness` or
  `PostgresWorkflowHarness`.
- `<Caller>Harness` where a suite runs the same tests through several callers on its one database,
  such as `NpgsqlHarness` and `EfContextHarness`.
- `Harness` where it is nested in a class, because the class and its suite say the rest, such as
  `PostgresScheduling.Harness`.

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

The rule covers the names of test methods only. **Check:**
[`TestMethodNameTests`](Architecture.Tests/TestMethodNameTests.cs) for the three blocks and their
PascalCase; review for what the blocks say.

## Test boundaries

The strategy's [kinds of tests](STRATEGY.md#kinds-of-tests) say which level catches which failure.

Use literal consumer payloads and migration inputs with independently stated expected outcomes.
Test the configured Gloaming or application behavior when it depends on a framework.
Architecture checks enforce the module and package dependency boundaries. They read each
shipping package's project file in place and check its compiled references, so a new package is
checked without an edit to them. The boundary rows of the
[package dependency tests](Architecture.Tests/PackageDependencyTests.cs) name the families,
optional packages and third-party dependencies that each package's closure must exclude, so a
project-file change that crosses one fails a named intent.
Every package not named for a vendor (`.Postgres`, `.SqlServer`, `.Sqlite`, `.RabbitMQ`, `.Kafka`) also
keeps the named database drivers, EF providers and broker clients (`Npgsql`,
`Microsoft.Data.SqlClient`, `Microsoft.Data.Sqlite`, the SQL Server and SQLite EF providers,
`RabbitMQ` and `Confluent`) out of its closure.
The packages in the same file's `ReferenceAllowlists` also have an allowlist of compiled references,
which catches a dependency that arrives transitively or through a declared project.
Use executable adoption tests to verify a fixture's behavior.

The Delivery suite proves the
[Kafka recipe](../modular-monolith-patterns/references/kafka.md)'s adapters against a real broker.

## Reports

A suite command writes a TRX and a Markdown report for each project into a folder named for the
project, under names made of the user, host and time, so a later run adds files. The folders are in
`.artifacts/reports/`, which Git ignores, under the suite's name (`fast/`, `library/`, `system/`).
Set `CI_REPORTS_DIR` to an absolute path to write them there instead, with the Wholesale runtime
diagnostics in `system/`. A `dotnet test --project` run writes reports only with
`--report-xunit-trx --report-xunit-markdown`, into `TestResults/` of the current directory or the
`--results-directory` you give; for Wholesale runtime diagnostics, set `WHOLESALE_RUNTIME_RESULTS`
to an absolute path.

CI keeps each job's `CI_REPORTS_DIR` as a run artifact for seven days, in the run's
**Artifacts** section: `reports-test-…`, `reports-integration-…` and `reports-app-…`. The
Wholesale artifact also holds the browser startup milestones, AppHost diagnostics and Playwright
traces.

## Repository tooling

The tests in [`eng/repository`](../eng/repository/README.md) check the changelog exclusions, image
pins and the root README's example. They run without .NET builds or containers. They do not replace
native restore/build, package README rendering, provider/runtime proofs or independent
code/architecture review.
