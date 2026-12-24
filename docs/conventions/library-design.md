# Library design conventions

Gloaming is a library, not a framework: it provides utilities, some of them vendor-specific,
and the consuming system owns the infrastructure. There is no required root runtime,
automatic module discovery, mediator, generic repository or workflow language. Use these
criteria when introducing or changing a library capability.

## Library test

Every new capability and every new guard must pass these four questions:

1. Can the consumer call it as a function, with its own connection and transaction, without
   registering anything with Gloaming?
2. Does it run only when the consumer invokes it or explicitly installs it?
3. Does each guard protect against something outside the consumer's control (a crash, a
   concurrent writer, untrusted input) rather than against the consumer's own code?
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

A deliberately invoked operation may own a bounded transaction or call consumer code.
Document exactly what is delegated; every other decision stays with the consumer.

## Verify the contract

Provide independent expected outcomes and relevant failure proofs: native rollback and
concurrency, uncertain completion and process recovery where the capability claims them.
A new package joins the package smoke consumer automatically, and its dependencies need a
reviewed row in the architecture tests' package table. Add
executable adoption in the owning suite or Wholesale when the capability needs it. Actual
provider tests establish provider support; an abstraction alone does not.

Code that two packages share is public API in the lowest package that owns the concept,
documented for capability and provider authors. Alternatively it moves into the single package
that uses it, or the two packages merge when they can't change independently. Packages share
no source, keep no copies and grant `InternalsVisibleTo` only to their own test assemblies
([ADR 0049](../adr/0049-package-boundaries-without-friend-access.md)). One kind of copy is
allowed: each vendor package may repeat a helper of a few lines that needs no shared concept,
because it deals only with the database, broker or driver, such as quoting an identifier.

Account for credentials, schema rollout, old/new writers and readers, stored identities,
retention and removal. Required gaps remain open until resolved or explicitly deferred.
Document supported limitations beside the owning package.

## Packages

These rules have names; cite them by name. **Check** says what enforces each one: a named test, or
review. Some older code predates a rule; new and changed code follows it.

### Package IDs

A package ID is `Gloaming.<Capability>[.<Sub>][.EntityFrameworkCore][.<Vendor>]`, so the ID tells
what the package needs. The `EntityFrameworkCore` segment is present exactly when the package
references EF Core. The vendor comes last and is spelled `Postgres`, `SqlServer`, `Sqlite`,
`RabbitMQ` or `Kafka`. **Check:** review.

### Namespaces

A package's root namespace is its package ID, and each namespace is declared in one assembly. A
`using` then tells which package is needed. A public type is in the package's root namespace or
in an `*Authoring` one. **Check:**
[`PackageDependencyTests`](../../tests/Architecture.Tests/PackageDependencyTests.cs) for the
namespaces of public types; review for the rest.

### Authoring namespaces

A new type that only capability or storage authors use lives in an `*Authoring` namespace under
the package's own, such as `Gloaming.EntityFrameworkCore.CapabilityAuthoring`. Consumers then
don't meet it in IntelliSense. The existing types for storage authors stay where they are, in
the `Gloaming.Messaging` namespace (such as `RetainedIncoming`, `AccountedFailure` and
`MessagingStorageRules`) and the `Gloaming.EventSourcing` namespace (such as `RetainedFeedPage`).
**Check:** review.

### Declared dependencies

A shipped package declares only what it compiles against. In particular, a vendor package
references its database driver only when its code names a driver type; otherwise the consumer's
connection supplies the driver, in the version the consumer chose. **Check:** review of the
package's row in
[`PackageDependencyTests`](../../tests/Architecture.Tests/PackageDependencyTests.cs).

### Vendor words

A package without a vendor suffix has no vendor's name in a public identifier or a message, so
that its contract holds on every database and broker. **Check:**
[`VendorNeutralityTests`](../../tests/Architecture.Tests/VendorNeutralityTests.cs) for vendor
words in public identifiers and provider package names in compiled strings; review for the
rest.

### Repeated registration

A registration that takes arguments throws `InvalidOperationException` when it is called again for
the same service, because a silently dropped second call hides a mistake such as a wrong table
name. The message names the service with its type arguments. A `TryAdd…` registration is the
exception: it ignores an equal repeat and throws when the arguments differ. A registration without
arguments can be repeated without effect. **Check:** review, and one test per registration family.

## Raw SQL

A package that issues its own SQL follows these rules, so that every database package behaves the
same way under the caller's connection. [ADR 0050](../adr/0050-messaging-storage-seam.md#adonet-convention)
gives the reasons and the details per database. **Check:** review.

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
  every host using that database reads one clock. A time that the caller supplies, such as a
  retention cutoff, is used as given. On SQLite the database's clock is the
  host's clock, and the SQLite packages support a single host.
- **Type mapping.** How a value is stored on one database is decided in that database's package.
- **Isolation.** Where correctness depends on the isolation level, the package checks it.

## Standing decisions

These decisions are settled. Reopen one only with a new fact, and say what is new. **Check:**
review, for all of them: a reviewer names the decision that a change contradicts.

### A second database proves a neutral contract

A contract that claims to be independent of the database has at least two database
implementations, and both pass the same behaviour suite. The second one exists to prove the
contract; it does not promise that every capability comes to every database. Row security stays
PostgreSQL-only, and the SQL Server packages need SQL Server 2022 or later. The
[database support table](../compatibility.md#database-support) states what is proven where.

### Due and recurring work comes to three databases

Due intents, contribution sets and recurrence run on PostgreSQL and on SQLite, the second
implementation that proves their contracts. SQL Server follows after 0.4.0 ([ADR
0050](../adr/0050-messaging-storage-seam.md#scope)).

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
