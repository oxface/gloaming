# Test strategy

Which kind of test proves a guarantee, where it lives and when it runs. A test exists because one
guarantee could break without it. The [test guide](README.md) says which suite owns what and how
to write a test, and [ADR 0039](../docs/adr/0039-test-suites-and-ci-layers.md) holds the decision
about suites and CI.

## Kinds of tests

| Kind | It proves | Do not repeat in it | Place and examples |
| --- | --- | --- | --- |
| Unit | A rule, a public return value, a retained payload or a refusal that needs no database, broker, host or process. | – | A `<Family>[<Area>].Tests` suite without a database: [actor establishment](../src/Gloaming.ActorIdentity/tests/ActorIdentity.Tests/AccessorTests.cs), [event history](../src/Gloaming.Events/tests/EventsHistory.Tests/HistoryTests.cs). |
| Shared behaviour | A guarantee that holds on several databases, in one body that each of them runs. | Refusals and text rules that a unit test proves. | The family's `tests/Behaviour`: [rebuild saving](../src/Gloaming.EventSourcing/tests/Behaviour/EventStore/RebuildSaveBehaviour.cs). |
| Provider integration | What one database, broker or framework does in its own way: mappings, transaction boundaries, credentials, delivery, locks, grants, catalogs, SQL text and cancellation. | The shared behaviour. | The suite of that database or broker: [deployed row security](../src/Gloaming.Tenancy/tests/TenancyPostgres.Tests/InventoryTests.cs). |
| Application | Families work together in one application, and a consuming module makes the right business decision and enforces the right authority. | A library guarantee. One case shows that the sample uses it. | `tests/<Subject>Composition.<Suite>`, and [Wholesale](../samples/Wholesale/IntegrationTests/README.md), where each test names the families it composes or the sample policy it protects. |
| System | The real host, identity provider, origin, cookies, browser and processes work together: the host establishes the intended graph, provisions it, exposes health and recovers across a process boundary. | Business rules and refusals that a lower level proves. | `Wholesale.SystemTests`: [runtime](../samples/Wholesale/SystemTests/RuntimeTests.cs), [Chromium journeys](../samples/Wholesale/SystemTests/BrowserTests.cs). |
| Architecture | Project references, package closures, the public surface and the package READMEs follow the reviewed lists and rules. | Behaviour. | [`Architecture.Tests`](Architecture.Tests/PackageDependencyTests.cs). |
| Package smoke | A consumer outside the repository restores the packed archives and compiles against them. | Behaviour. | [PackageSmoke](PackageSmoke/README.md). |
| Repository checks | Names, suites, links, image pins, changelog exclusions and the root README's example follow the rules. | Anything the compiler or an analyzer checks. | [`eng/repository`](../eng/repository/README.md). |

## Where a new test goes

A rule about project references, the public surface or the package READMEs goes to
`Architecture.Tests`, one about the packed archives to the package smoke and one about other
repository files to `eng/repository`. For any other test, take the first answer that fits.

1. Does it need the AppHost or a browser? Write a system test. Add one only for a failure that
   nothing below can show.
2. Can a test show it without a database, broker, host or process? Write a unit test. This includes
   argument checks, budgets and defaults of a type that also has database tests.
3. Is it about several families together, or about a sample's policy? Write it in
   `tests/<Subject>Composition.<Suite>`, or in Wholesale when a sample policy is part of it.
4. Must it hold on more than one database? Write it in the shared body. When it needs an EF model or
   a connection but the database decides nothing about its outcome, prove it on SQLite alone.
5. Is it about one database, broker or framework, or about a process? Write it in the suite for it.

## Rules

Cite a rule by its name. Review enforces each one unless its **Check** says otherwise.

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
[one type per file](../docs/conventions/dotnet.md#one-type-per-file). `Behaviour.cs` holds no test.
A derived class with tests of its own is declared in a file of its own, and may keep them in part
files named after it.

One exception to where a body is: `StorageComposition.IntegrationTests` holds
[its own](StorageComposition.IntegrationTests/RegisteredStorageBehaviour.cs), because a root suite
has no family and this one runs all three databases itself.

These guarantees have a case in several suites instead of a body:

- Messaging, in the `RegistrationTests` of its database suites: the cases about registering a store,
  a dispatcher or a workflow. Each calls the registration methods of its own package, and the
  packages do not have the same ones.
- Messaging, on PostgreSQL and SQLite, for the same reason:
  `ContributionSet_LargerThanItsStoreAccepts_IsRejectedBeforeUsingTheTransaction` tests a limit that
  a registration method takes, and
  `ClosedIntentRetention_WithAnInvalidScopeOrBatchSize_IsRejectedBeforeUsingTheTransaction` a static
  method of each package.
- Messaging, on SQL Server and SQLite:
  `StorageOperations_AfterTheirTransactionEnded_AreRefusedByName`, because Npgsql refuses an ended
  transaction itself.
- Messaging, on PostgreSQL and SQL Server:
  `TableName_OverTheIdentifierLimit_IsRejectedBeforeUsingTheConnection`, because SQLite has no such
  limit.
- Messaging, on SQLite: `Dispatchers_ConcurrentOnOneBacklog_ShareItAndPublishEachMessageOnce`,
  because the rest of
  [its body](../src/Gloaming.Messaging/tests/Behaviour/Storage/OutboxCompetitionBehaviour.cs) needs
  concurrent writers.
- Agents, on SQLite: the two cases of `SqliteDuplicateSequenceTests`, because two appends cannot
  overlap there, as they do in
  [the body](../src/Gloaming.Agents/tests/Behaviour/CompetingAppendBehaviour.cs).
- Agents, on PostgreSQL and SQLite:
  `TranscriptEntry_ReadByAKeyOfOtherCaseOrTrailingSpaces_IsNotFound`, because SQL Server finds the
  entry.
- EventSourcing, on PostgreSQL and SQLite:
  `FeedCommand_InATurnActivationOrRead_HasTheConnectionStringsCommandTimeout`, because each driver
  shows a command's timeout in a way of its own.

### Second runs

Run a shared body in full once per database, through the plain driver where the package has one.
Give another driver, mapper or database setting only the cases that reach code or locks of its own,
and say in a comment on the deriving class which difference it is there for.

One exception: on PostgreSQL and SQL Server, Messaging's run through an EF context repeats the
[competing outbox cases](../src/Gloaming.Messaging/tests/Behaviour/Storage/OutboxCompetitionBehaviour.cs)
too, although they reach no code of their own there. The cases about the caller pass with an EF
adapter that gives several contexts one connection, because their dispatchers never use it at the
same time.

### Suite suffixes

A test project's name selects its suite. Give it the suffix for what the suite starts, never for how
long it runs. The suffix does not say which kind of test a suite holds: a provider integration test
on PostgreSQL or SQLite belongs in a `.Tests` suite.

| Suffix | Suite | For a suite that starts | Command |
| --- | --- | --- | --- |
| `.Tests` | Fast | Nothing, SQLite, or at most one shared disposable PostgreSQL container per project; no child processes. | `npm test` |
| `.IntegrationTests` | Library | SQL Server, a broker or a child process. | `npm run test:integration` |
| `.SystemTests` | Wholesale system | The AppHost, with real OIDC and Chromium end to end. | `npm run test:app` |

**Check:** [`ProjectNameTests`](Architecture.Tests/ProjectNameTests.cs) rejects a project that takes
the test runner without a suite's name and a test project that is not in the solution. The
[suite tests](../eng/repository/test-suites.test.ts) reject a Fast suite that declares a fixture
type more than once: xUnit creates one instance per assembly, class or collection fixture
declaration, so a class fixture of the assembly fixture's type starts a second container. Review
checks what a suite starts.

### One suite per package and database

Write one suite for each package, or area of a package, and database, named
`<Family>[<Area>][<Database>].<Suite>`. A suite that starts a database names it, so that the name
shows what the suite needs to run. Suites that prove processes or cross families are named for what
they prove instead. Put a mapping package whose own suite would hold fewer than about 30 cases into
its family's suite for the same database.

A family suite's namespaces start with `Gloaming.<Family>[.<Area>].<Suite>`, where the area includes
the database. A Wholesale suite's project is named `Wholesale.<Suite>`, and its namespaces start
with `Gloaming.Samples.Wholesale.<Suite>`. Root suites in `tests/` name no family.

**Check:** [`ProjectNameTests`](Architecture.Tests/ProjectNameTests.cs) checks the family and the
suffix in a suite's name and folder, and that the namespaces of its sources start with the root
namespace its name gives, which for a root suite is `Gloaming.<Subject>Tests`; review checks the
rest.

### Split a large test class

Split a test class that has grown hard to read into several classes, by subject. Part files do not
split it: a class spread over part files is still one class. No count of lines decides a split, and
no file or class has a line limit, but do not make a habit of classes of a thousand lines and more.

Split a shared test body the same way, and derive each part in the suite of each database that runs
it. A second run can then derive only the parts that use code of its own, which helps it meet
[Second runs](#second-runs).

xUnit runs the cases of one class one after another and different classes side by side, unless a
`[Collection]` or the suite's `AssemblyInfo.cs` says otherwise, so a split can also shorten a suite
whose time one class sets. All classes of a suite share a container that `AssemblyInfo.cs` declares;
a class fixture starts once for each class that declares it.

Split first, run cases in parallel second: set
`[assembly: Parallelization(Mode = ParallelMode.All)]` only for a suite whose cases cannot be
separated into classes, and measure that it helps.

Two suites are split by subject and keep the setting. `MessagingPostgres.Tests` measured faster with
it. `MessagingSqlServer.IntegrationTests` measured no clear difference, but without it a long class
that starts last would add its time to the suite.

### A broker or a process is the last choice

Use one only when the broker, or the start, stop or death of a process, is what the test is about.
Prove what an envelope says without a broker.

### A test can fail for the reason in its name

Show it once, by breaking the code, when you write the test. A test that would pass if the two
actors never met does not prove competition.

### Removing a test

A pull request that removes a test names the test that still proves its guarantee, unless the
guarantee goes with it.

## When they run

[CI](../docs/development.md#ci) validates every ready pull request and every push to `main`; a
draft runs nothing. Each of these runs has every stage, and each test stage runs every project of
its suite.

| Stage | Budget |
| --- | ---: |
| `checks` | – |
| `build` | – |
| `package` | – |
| `test` (Fast) | – |
| `integration` (Library) | 7:30 |
| `app` (Wholesale system) | – |
| Whole run | 11:00 |

A pull request that takes a stage or the whole run over its budget, or adds time to one that is
already over it, says what it will cut.

A stage runs three suites at a time and starts them in the order in which the platform's file search
returns them. The platform has no option for another order, so the longest suite may start last.

There is no nightly run, because every pull request and every push to `main` runs everything. Add
one only for a check that is too slow for that and that somebody reads. CI does not retry a failed
test. When a test fails at random, rerun the failed jobs and report the test; afterwards it is
repaired or removed.
