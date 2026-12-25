# Architecture decisions

These records explain accepted architectural choices. Family-local contracts define current
public interfaces, setup and supported limits.

## What a record holds

A record holds the context, the decision, the rejected alternatives and the consequences, so that
a reader learns why the choice was made. How the mechanism works, its setup and its limits live
in the package's guide, which the record links. Some older records still hold such detail; new
and changed records follow the rule. It is enforced in review.

## Dates and statuses

Each record opens with `Date: YYYY-MM-DD. Status: <status>.`, where the date is when the
decision was accepted and the status is one of:

- **Accepted**: the maintainer approved the decision, but it is not yet fully in effect on
  `main`. A partly implemented record stays Accepted and its status line names the parts in
  effect on `main` and the parts still pending.
- **Implemented**: the decision is fully in effect on `main`, whether in the libraries,
  samples, application guidance or repository tooling. It need not be in a release.

A record reads as the current decision. When a later decision changes part of it, edit its
body in place, and its status line when that changes; Git keeps the earlier text, so a record
carries no dated amendments. When a decision is merged into another record or replaced as a
whole, delete its record and update every link to it. Its number is retired: no later record
reuses it.

## Records

| Decision | Owning boundary |
| --- | --- |
| [0001 Opaque operation identities](0001-opaque-operation-identities.md) | Consumer-owned keys; independent attribution and tenancy. |
| [0002 Native HTTP actor establishment](0002-explicit-http-actor-establishment.md) | Effective native policy principal and explicit mapping. |
| [0005 Aggregate writes and rebuilding](0005-aggregate-writes-and-rebuilding.md) | Package-free aggregate core; direct staging with the required main inline state in the caller's transaction; header-stamp optimistic conflicts; rebuilds that save inside the caller's transaction; explicit regeneration attempts with narrow retries. |
| [0009 Transactional outbox](0009-transactional-outbox.md) | Enqueue on the caller's transaction; a lease committed before publication, fenced completion and failure accounting, unreadable rows dead-lettered, conditional operator retry. |
| [0010 Durable inbox](0010-durable-inbox.md) | Committed intake before acknowledgement; one processing step in the caller's transaction under a held row lock; savepoint failure accounting, unreadable rows dead-lettered, receipt-generation-conditional retry. |
| [0011 Explicit audit](0011-explicit-transactional-audit.md) | Selected accepted changes, staged in the transaction that owns them; a save guard that refuses exactly two things and reads nothing from the database; native provider configuration. |
| [0012 Diagnostic context](0012-durable-diagnostic-context-and-native-telemetry.md) | Retained W3C context, attempt instrumentation in the Messaging dispatch and processing bases, native host telemetry subscriptions. |
| [0014 Durable continuations](0014-bounded-durable-continuations.md) | Saved methods plus atomic request progress, stored with SQL on the caller's transaction. |
| [0016 Local reactions](0016-local-domain-event-dispatch.md) | Composable capture, explicit source selection and bounded waves. |
| [0021 Message transports](0021-optional-rabbitmq-session-lifecycle.md) | The broker's own client for publishing and receiving; one package per broker with one envelope mapping and fixed names (RabbitMQ, Kafka), both proven by one shared suite; no transport interface, receive loop or ordering key; an optional RabbitMQ session for resource ownership, setup and cleanup. |
| [0023 Logical command receipts](0023-logical-command-receipts.md) | Explicit full-key serialization and retained results on the caller's transaction, on PostgreSQL, SQL Server and SQLite; module-lifetime evidence. |
| [0024 Finite due intents](0024-finite-due-intent-handoff.md) | Neutral contract with PostgreSQL and SQLite storage; every write at once on the caller's transaction; locked suppression; release copies a bounded batch into the outbox in one database step; consumer clock and business policy. |
| [0025 Bounded recurring intents](0025-bounded-recurring-intents.md) | Optional retained generation/progress and forward calendar evaluation; explicit missed choices and finite staging in the caller's transaction; unreadable progress fails planning, stop still works. |
| [0027 Technical contribution completion](0027-technical-contribution-completion.md) | Neutral contract with PostgreSQL and SQLite storage; retained named content, consumer-selected technical count and one atomic completion/timeout notice; unreadable generations fail; business acceptance remains consumer-owned. |
| [0028 Committed feed and projection generations](0028-committed-feed-and-projection-generations.md) | A neutral feed contract with one package per database (PostgreSQL, SQLite), trigger capture into one canonical envelope, bounded transactional secondary projections on the caller's transaction and fenced generation selection; SQLite's weaker single-writer contract; consumer source/output/deployment policy. |
| [0031 Native agent persistence](0031-native-agent-persistence.md) | Native MAF checkpoints and history, optional visible transcripts and caller-owned transactions, which the checkpoint and history stores also run without; each checkpoint and history snapshot has a byte budget. |
| [0032 Typed evaluations](0032-typed-evaluation-execution.md) | Independent execution targets, native metrics and bounded attempt execution. |
| [0033 Compatible library assembly identities](0033-compatible-library-assembly-identities.md) | Stable CLR binding identity, independent package versions and retained-reader obligations. |
| [0034 Durable JSON and text admission](0034-durable-json-admission.md) | One fixed `JsonAdmission` and `TextAdmission` rule, including a number-expansion bound, in the dependency-free `Gloaming.Json` package for envelopes, contribution values, event appends and audit entries; each store sets its own UTF-8 size budget; PostgreSQL Messaging readers hand payloads on without rendered whitespace; wrapper readers derive their depth; readback admission only checks. |
| [0035 Release pipeline](0035-release-pipeline.md) | Validate once on the release PR; merging tags a draft release, packs and smokes the tag, publishes from an isolated job after the maintainer's approval, fails closed on an already-published version, then publishes the release. |
| [0037 Pre-1.0 distribution](0037-pre-1.0-distribution.md) | The NuGet train starts at 0.1.0; consumers install the application patterns from a release tag; no retained-data compatibility before 1.0. |
| [0039 Test suites and CI layers](0039-test-suites-and-ci-layers.md) | Suite selection by project name; a caller of the shared CI workflow with one required check, affected suites on pull requests and every suite on `main`; suites are named `<Family>[Area].<Suite>`; each Fast project shares at most one PostgreSQL container and declares each fixture type once. |
| [0041 PostgreSQL tenant row security scope](0041-postgres-tenant-row-security-scope.md) | Transaction-local default retained; opt-in connection reads and same-tenant adoption bound to an observed owner transaction; `uuid` ownership, policy-only tables, policy deployment from the model with a deployed-policy verifier, and tenantless lanes with exempt-role policies; no core Tenancy change. |
| [0049 Package boundaries without friend access](0049-package-boundaries-without-friend-access.md) | Shipped packages grant `InternalsVisibleTo` only to their own test assemblies; shared code is public API in the lowest owning package, moves into its one user, or the packages merge; no shared source, and no copies except a non-public helper of a few lines about a database, broker or driver; a package is a core, utility, adapter or vendor package, with no separate abstractions package and none only for registration. |
| [0050 Messaging storage seam](0050-messaging-storage-seam.md) | Messaging contracts in `Gloaming.Messaging` keyed by an unconstrained store type and run on the caller's transaction or connection; one ADO.NET storage package per database (PostgreSQL, SQL Server, SQLite), with each sequence that is the same on every database once in a neutral abstract base whose protected steps the database packages implement; a thin EF adapter, EF-free Hosting and optional EF mappings of the tables for migrations; no public provider interface, SQL-dialect layer or save guard for the Messaging tables. |
| [0051 Persistence model](0051-persistence-model.md) | Gloaming writes its own rows with SQL on the caller's transaction, and through EF only rows of the consumer's EF model; a complete list of the operations that own their transaction; the consumer owns every schema; each family's SQL storage has one package per database, and a further database comes with its first consumer. |
| [0052 Storage verification](0052-storage-verification.md) | A live table compared with the DDL text through a temporary table, never committed; one message for every difference; one call, which nothing makes for the application, over what the registration methods recorded as keyed services; a neutral package with a small interface and one package per database. |

Gaps in the numbering are retired records. 0007, 0013, 0015 and 0022 were withdrawn before
0.1.0, and 0029 was deleted with the wakeup recipe it recorded. 0006, 0008 and 0017 are part of
0005; 0019 of 0009; 0018 and 0020 of 0010; 0040, 0042, 0044, 0045, 0046 and 0048 of 0034; and
0036 and 0038 of 0035. 0043 is divided among 0009, 0010, 0024, 0025 and 0027, and 0047 between
0011 and 0049. Sample and recipe
records moved beside their subject: 0003 to the
[Access module](../../samples/Wholesale/modules/Access/README.md#why-access-is-application-code),
0004 to the [Wholesale modules](../../samples/Wholesale/modules/README.md#boundaries), 0026 to
the [entity-work recipe](../../modular-monolith-patterns/references/entity-work.md) and 0030 to the
[Kafka recipe](../../modular-monolith-patterns/references/kafka.md).
