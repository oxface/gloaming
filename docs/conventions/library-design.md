# Library design conventions

Gloaming is a library, not a framework: it provides utilities, some of them vendor-specific, and the
consuming system owns the infrastructure. There is no required root runtime, automatic module
discovery, mediator, generic repository or workflow language. Use these criteria when introducing or
changing a library capability. This page records no exception to a rule: code that breaks a rule is
a defect, and either the code is repaired or the rule is corrected. Review enforces each rule unless
its **Check** says otherwise.

## Library test

Every new capability and every new guard must pass these four questions:

1. Can the consumer call it as a function, with its own connection and transaction, without
   registering anything with Gloaming?
2. Does it run only when the consumer invokes it or explicitly installs it?
3. Does each guard protect against something outside the consumer's control (a crash, a concurrent
   writer, untrusted input) rather than against the consumer's own code? A guard against that code
   belongs only to a capability whose own subject is what the application may not do, as an audit
   trail exists so that the application doesn't edit its entries through EF. That subject is decided
   before the guard; a guard doesn't bring one with it.
4. Do schema, migration and deployment remain artefacts in the consumer's repository that it
   can read and change?

## Establish the obligation

Identify a concrete repeated failure or integration protocol in executable consumers.
Compare it with ordinary native APIs, including registration, configuration, ordering,
failure handling, cleanup and operational cost. A useful native application recipe can be
the right outcome. Consumers own domain rules, module Contracts, tenant admission, resource
permissions, payload meaning, schemas and migrations, transport routes, deployment and
operational policy.

## Describe the complete adoption surface

State the selected dependencies, registration, native model, transaction/context ownership,
ordering, cancellation, failure disposal and deployment obligations. Show consumer code
using the public API. A fixed technical table or provider-specific mechanism is acceptable
when its supported model and constraints are explicit.

A deliberately invoked operation may own a bounded transaction
([Transactions and connections](#transactions-and-connections)) or call consumer code.
Document exactly what is delegated; every other decision stays with the consumer.

## Verify the contract

Provide independent expected outcomes and relevant failure proofs: native rollback and
concurrency, uncertain completion and process recovery where the capability claims them.
A new package joins the package smoke consumer and the architecture tests automatically. Add
executable adoption in the owning suite or Wholesale when the capability needs it. Actual
provider tests establish provider support; an abstraction alone does not.

Code that two packages share is public API in the lowest package that owns its concept, documented
for capability and provider authors. Alternatively it moves into the single package that uses it, or
the two packages merge when they can't change independently. Packages share no source, keep no
copies and grant `InternalsVisibleTo` only to their own test assemblies ([ADR
0049](../adr/0049-package-boundaries-without-friend-access.md)). What a package writes for a
statement or an EF mapping of its own is no copy where it looks like another package's, because the
two change apart: the command with its SQL text and parameters, the [quoting](#raw-sql) of a name or
a text, the reading of its rows and of its database's error codes, the declaration of a column with
its type and length, and the mapping of a check. Nor are the operations, their steps and the
registration methods that each database package [keeps as its
own](../adr/0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface). A rule about
the data that such code applies has one place all the same, such as which columns of a feed's source
need a value, how many bytes a feed's key may have, or that the age of a message is never negative.
**Check:** [`SharedHelperTests`](../../tests/Architecture.Tests/SharedHelperTests.cs) refuses a
non-public top-level static class of one name in two packages, and
[`PackageDependencyTests`](../../tests/Architecture.Tests/PackageDependencyTests.cs) a grant to
anything but the family's test assemblies; review for the rest.

Expose a member only for a use the package supports. Applications do not derive from the base
classes that Gloaming's database packages implement, including `TableVerification`, or implement
`IStorageVerification`. They are open to derivation only so that Gloaming's packages can share them
([ADR 0050](../adr/0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface),
[ADR 0052](../adr/0052-storage-verification.md#four-packages-and-an-interface-between-them)).
**Check:** review the public API diff against the package documentation.

Account for credentials, schema rollout, old/new writers and readers, stored identities,
retention and removal. Required gaps remain open until resolved or explicitly deferred.
Document supported limitations beside the owning package.

## Packages

These rules have names; cite them by name. **Check** says what enforces each one: a named test, or
review.

### Package layers

Give each package one of four layers, so that a consumer can tell from the ID what it brings.
[ADR 0049](../adr/0049-package-boundaries-without-friend-access.md#package-layers) has the reasons.

- **Core**, such as `Gloaming.Messaging`: the contracts and the neutral code of a family, or of one
  part of it, together in one package. Its ID has no `.Core` or `.Abstractions` suffix. A family
  whose rows all belong to the consumer's EF model needs no core.
- **Utility**, such as `Gloaming.Json`: code that several families share.
- **Adapter**, such as `Gloaming.Messaging.Hosting`: connects a family to a framework that the
  application already has, which is EF Core, ASP.NET Core or the generic host.
- **Vendor**, such as `Gloaming.Messaging.Postgres`: one package for each product that a consumer
  picks out of several for the same job, such as a database, a broker or a cron library. The product
  is the last word of the ID.

A library that a family is about, such as Microsoft Agent Framework for Agents, is not a vendor
there. **Check:** review.

### No package for registration

A registration method lives in the package whose service it registers. Add no package that only
registers other packages
([ADR 0049](../adr/0049-package-boundaries-without-friend-access.md#package-layers)). The packages
feel like one product because each does the same thing in the same way. **Check:** review.

### Package IDs

A package ID is `Gloaming.<Family>[.<Sub>][.<Adapter>][.<Vendor>]`, so the ID tells what the package
needs. The adapter is `EntityFrameworkCore`, `AspNetCore` or `Hosting`, and `EntityFrameworkCore` is
present exactly when the package references EF Core. A database or broker is spelled `Postgres`,
`SqlServer`, `Sqlite`, `RabbitMQ` or `Kafka`. **Check:**
[`ProjectNameTests`](../../tests/Architecture.Tests/ProjectNameTests.cs) for the family and the
folder; review for the rest.

### Namespaces

A package's root namespace is its package ID, and each namespace is declared in one assembly. A
`using` then tells which package is needed. A public type is in the package's root namespace or
in an `*Authoring` one. **Check:**
[`PackageDependencyTests`](../../tests/Architecture.Tests/PackageDependencyTests.cs) for the
namespaces of public types; review for the rest.

### Authoring namespaces

A type that only authors of capabilities, storage or transports use lives in an `*Authoring`
namespace under the package's own, such as `Gloaming.EntityFrameworkCore.CapabilityAuthoring`.
Consumers then don't meet it in IntelliSense. A type that the package's guide offers to applications
stays in the root namespace, also when authors use it. `ISaveCapability<TContext>` is there because
applications
[write save capabilities](../../src/Gloaming.EntityFrameworkCore/README.md#write-a-capability) too,
and `MessagingStorageRules` because the guide gives applications its
[key rule](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md#shared-storage-rules).
**Check:** review.

### Declared dependencies

A shipped package declares only what it compiles against. In particular, a vendor package
references its database driver only when its code names a driver type; otherwise the consumer's
connection supplies the driver, in the version the consumer chose. **Check:** review of the
package's project file.

### Vendor words

A package without a vendor suffix has no vendor's name in a public identifier or a message, so
that its contract holds on every database and broker. **Check:**
[`VendorNeutralityTests`](../../tests/Architecture.Tests/VendorNeutralityTests.cs) for vendor
words in public identifiers and provider package names in compiled strings; review for the
rest.

### Repeated registration

A registration that is repeated for the same service throws `InvalidOperationException` when the
repeat could ask for something else than the first, because a silently dropped second call hides a
mistake such as a wrong table name or another failure policy. The message names the service with its
type arguments. So a method that takes a value, or a type argument that chooses the implementation,
throws for every repeat, an equal one included: it does not compare the two calls. A method that
takes neither changes nothing when it is repeated, and neither does one whose only argument is an
optional callback, when the repeat leaves it out. A method that adds one of several implementations
of a service, as `AddSaveCapability` does, compares instead, because other registration methods call
it: the same implementation with the same lifetime changes nothing, and with another lifetime it
throws. A hosted worker is a polling loop and not a bound service: a second `Add…Worker` call adds a
worker beside the first. **Check:** review, and one test per registration family.

### Table names

Name a table in one form across a family, in every constructor, registration and DDL function, so
that what a consumer learned for one table works for the next. Messaging takes a `StorageTable`, and
the command receipts take the schema and the table name as two strings. Two families need not share
a form, because that would make one depend on the other. **Check:** review.

## Raw SQL

A package that issues its own SQL follows these rules, so that every database package behaves the
same way under the caller's connection. [ADR 0050](../adr/0050-messaging-storage-seam.md#adonet-convention)
gives the reasons, and the README of each database package the details of its database. **Check:** review.

- **Base types.** Commands come from `DbConnection.CreateCommand()` with `DbParameter`s. Name a
  driver type only for what the base types cannot express.
- **Timeouts.** Never set `CommandTimeout`; the consumer's connection default decides.
- **Quoting.** Each database package quotes identifiers in one function and applies it to a
  validated table identity.
- **Driver errors.** A database package that classifies driver errors does so in one public type,
  so that each error code is interpreted once.
- **No EF raw SQL.** Storage that also serves callers without EF does not use `ExecuteSql…`,
  `FromSql…` or `SqlQuery…`.
- **Database time.** A statement that needs the current time takes it from the database, so that
  every host using that database reads one clock. References that mean one moment share one read,
  because `clock_timestamp()` and `SYSDATETIMEOFFSET()` are read again at each reference. On
  PostgreSQL a statement uses `statement_timestamp()` for such a moment and for a time that it
  compares rows with: it has one value for the whole statement, so it can bound an index scan, which
  a volatile clock can't. It uses `clock_timestamp()` for a time that stands alone. Never use
  `now()`, which stays at the start of the caller's transaction. On SQL Server a command declares
  the time once, as a variable, and refers to the variable. A column default is a time of its own
  for its column, and reads `clock_timestamp()` or `SYSDATETIMEOFFSET()` itself. A time that the
  caller supplies, such as a retention cutoff, is used as given. On SQLite the database's clock is
  the host's clock, and the SQLite packages support a single host.
- **Type mapping.** How a value is stored on one database is decided in that database's package.
- **Key columns.** In Gloaming's DDL, a text column in a primary key, unique constraint or index
  uses `COLLATE "C"` on PostgreSQL, `Latin1_General_100_BIN2` on SQL Server and the default `BINARY`
  on SQLite. Keys that differ only in case stay apart, and the index order is independent of the
  host's locale.

## Transactions and connections

Write every operation that uses a database, with SQL or through EF, to these rules.
[ADR 0051](../adr/0051-persistence-model.md) has the model behind them. **Check:** review.

- **The caller owns both.** Work in the caller's transaction and on its connection. Never end that
  transaction, and never open or close a connection that was passed in.
- **Owned transactions.** Begin a transaction only in an operation that needs several, or that is
  itself the whole operation. The first kind takes an open connection. The second kind takes a scope
  factory when it runs consumer code. Say in the name or the summary that the operation commits, and
  add it to the [list of owners](../adr/0051-persistence-model.md#operations-that-own-a-transaction).
- **Refusals.** Check the caller's transaction before the first statement. A write refuses a
  missing one, unless its row is harmless when the caller's other changes never commit, because
  nothing refers to it until the caller's own row does. The agent history and the checkpoints are
  such rows, and a turn then holds no transaction across the calls to a model
  ([ADR 0031](../adr/0031-native-agent-persistence.md)). Every operation, reads included, refuses an
  ended one, one of another connection and an isolation level that its SQL cannot use. A write with
  SQL also refuses an ambient `System.Transactions` transaction: the caller's explicit transaction
  is not part of it, so the row would stay when the ambient one rolls back. Throw
  `InvalidOperationException`, and name the operation and what it needs.
- **One check for EF.** An operation of an EF package decides with one shared check whether the
  context's transaction is open. A `CurrentTransaction` that is not null does not prove it, because
  EF keeps its object when the native transaction ends underneath it. Where the driver refuses an
  ended transaction, as Npgsql does, an interceptor that EF calls for each statement may instead
  compare the statement's native transaction with the context's.
- **Consumer code.** When an operation that writes with SQL runs consumer code inside the caller's
  transaction, detect that the code ended or replaced that transaction. On PostgreSQL, guard the call
  with a savepoint, because Npgsql can return the same transaction object for the next transaction.
  A function that only returns a value, such as a calendar, an envelope factory or a failure policy,
  needs no guard.
- **Owned commits.** Don't pass the caller's token to a commit that the library owns, because a
  commit cancelled in flight leaves its outcome unknown. A commit that fails leaves it unknown too:
  report it to the caller as not confirmed, and don't repeat it unless a repeat leaves the same
  state. A commit that a hosted worker makes itself has no caller. The worker logs the exception,
  and its next attempt must be right whether or not the commit reached the database.
- **Saves.** Save the consumer's context only where the caller asked for that save
  ([ADR 0051](../adr/0051-persistence-model.md#sql-leads)).

## Standing decisions

These decisions are settled. Reopen one only with a new fact, and say what is new. **Check:**
review, for all of them: a reviewer names the decision that a change contradicts.

### A second database proves a neutral contract

A contract that claims to be independent of the database has at least two database
implementations, and both pass the same behaviour suite. The second one exists to prove the
contract; it does not promise that every capability comes to every database. Row security stays
PostgreSQL-only, and the SQL Server packages need SQL Server 2022 or later. See the
[database support section](../compatibility.md#database-support) for the coverage it lists.

### Due and recurring work comes to three databases

Due intents, contribution sets and recurrence are meant for all three databases. PostgreSQL and
SQLite have them, and SQLite is the second implementation that proves their contracts ([ADR
0050](../adr/0050-messaging-storage-seam.md#scope)). SQL Server has due intents and recurrence, and
does not have contribution sets.

### A capability may await its first consumer

A capability that no application uses yet is reviewed and fixed so that one can adopt it. Having
no consumer yet is not a reason to remove it.

### A further database or broker comes with its first consumer

Gloaming stores on PostgreSQL, SQL Server and SQLite, and maps envelopes for RabbitMQ and Kafka. A
package for a further database or broker is added with the first consumer that uses it, and it passes
the shared suites ([ADR 0051](../adr/0051-persistence-model.md#one-package-per-database),
[ADR 0021](../adr/0021-optional-rabbitmq-session-lifecycle.md#the-transport-seam)).

### Gloaming's tables use `snake_case` column names

Every column that Gloaming names, in DDL text or in an EF mapping, is in `snake_case`, so that grants,
policies and reports written by hand read alike for every table.

### Shared storage code is base classes

A sequence that is the same on every database lives once, in the neutral package, as an abstract
base class with protected steps that the database packages implement. There is no public provider
interface and no SQL dialect layer, because either would make every storage step a supported
public operation ([ADR 0050](../adr/0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface)).

In Messaging, such a sequence also has a role interface when the consumer, a worker or another store
calls it whole, such as `IOutboxDispatcher<TStore>`, so that the calling code names no database. The
command receipts and the event feed have none, because their callers take the neutral base class
itself. A caller of both Messaging and the receipts therefore names a Messaging store by a type
argument, as in `IOutbox<TStore>`, and takes a receipt store as the keyed service
`[FromKeyedServices(typeof(TStore))] CommandReceiptStore`: the base class has no type parameter, and
a type argument would take a further type only to carry the store key
([ADR 0050](../adr/0050-messaging-storage-seam.md#the-store-key-and-the-contracts-in-gloamingmessaging)).

### Maintained tools before custom ones

Use a tool or service that others maintain, configured rather than wrapped, before writing one for
this repository. A custom script needs a reason that such a tool does not meet. The choices made so
far:

- Docker is the only supported [container runtime](../development.md#native-provider-and-process-tests).
- lychee checks the [local links](../../eng/repository/README.md#local-links).
- Renovate proposes [dependency updates](../../eng/repository/README.md#dependency-updates) from
  the shared preset in `oxface/workflows`. Dependabot only raises security alerts.

### Wholesale is not a template

[Wholesale](../../samples/Wholesale/README.md) is a composition suite and a worked sample: it
proves that the families work together in one application and shows how. It runs on PostgreSQL
only and does not grow to demonstrate more. For the structure of an application, follow the
[modular monolith patterns](../../modular-monolith-patterns/README.md).

## Review and maintain

Delivery, review and documentation placement follow the [repository workflow](repository.md).
Architecture decisions follow [Domain docs](../agents/domain.md) and the
[ADR rule](../adr/README.md#what-a-record-holds).
