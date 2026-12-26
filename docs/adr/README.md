# Architecture decisions

These records explain accepted architectural choices. Family-local contracts define current
public interfaces, setup and supported limits.

## What a record holds

A record holds the context, the decision, the rejected alternatives and the consequences, so that
a reader learns why the choice was made. How the mechanism works, its setup and its limits live
in the package's README or guide, which the record links. A measurement, a prototype or a script
stays out; when its result is a reason, the record states the result in a sentence. This is enforced
in review.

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

| Decision | What it says |
| --- | --- |
| [0001 Opaque application keys for operation context](0001-opaque-operation-identities.md) | Tenants and actors are identified by text keys that the consumer chooses. |
| [0002 Establish HTTP actors after the endpoint's authentication](0002-explicit-http-actor-establishment.md) | The actor of an HTTP request comes from the user that the endpoint's policy authenticated, through a mapping that the consumer writes. |
| [0005 Aggregate writes and rebuilding](0005-aggregate-writes-and-rebuilding.md) | Events, stream header and current state are saved in the caller's transaction; a stamp on the header detects lost races; a repair of the state is an operation that somebody calls. |
| [0009 Transactional outbox](0009-transactional-outbox.md) | A message is stored with the business change and published later under a lease; what a failed publication, a dead letter and a redrive mean. |
| [0010 Durable inbox](0010-durable-inbox.md) | A delivery is stored before it is acknowledged and processed in one transaction with its effects; how failures and repeats are recorded. |
| [0011 Explicit audit in the transaction of the change](0011-explicit-transactional-audit.md) | The consumer stages an audit entry in the transaction of the change; a save guard refuses two things and queries nothing. |
| [0012 Durable diagnostic context and .NET telemetry](0012-durable-diagnostic-context-and-native-telemetry.md) | A message carries its trace context through the database; dispatch and processing use .NET's own tracing, metrics and logging. |
| [0014 Durable continuations](0014-bounded-durable-continuations.md) | A process that waits for replies is stored as its state and the name of the method that continues it, and advances on the caller's transaction. |
| [0016 Event reactions before the save](0016-local-domain-event-dispatch.md) | Any object can raise events; their reactions run in order inside the save, without a base class. |
| [0021 Message transports: the broker's own client and one envelope mapping per broker](0021-optional-rabbitmq-session-lifecycle.md) | Applications use the broker's own client; one package per broker maps the envelope; no transport interface; an optional session for RabbitMQ connections. |
| [0023 Logical command receipts on the caller's transaction](0023-logical-command-receipts.md) | A retried command gets its first result, from a receipt that commits with the work; one lock and one text rule per key. |
| [0024 Finite due intents and their handoff to the outbox](0024-finite-due-intent-handoff.md) | A message for a later time is stored with the business change, can be cancelled until its release, and is copied into the outbox inside the database. |
| [0025 Bounded recurring intents](0025-bounded-recurring-intents.md) | A schedule stages its next occurrences as due intents, in bounded steps; missed occurrences are an explicit choice. |
| [0027 Technical contribution completion](0027-technical-contribution-completion.md) | Several expected contributions reach one outcome, completed or timed out, and send one message for it. |
| [0028 Committed event feed and projection generations](0028-committed-feed-and-projection-generations.md) | Triggers capture committed events of many streams in one order; projections read them in bounded turns; PostgreSQL and SQLite. |
| [0031 Persistence of MAF state and visible conversations](0031-native-agent-persistence.md) | MAF's own history and checkpoints and a separate visible transcript are stored as immutable rows, each with a size budget. |
| [0032 Typed evaluations with .NET metrics](0032-typed-evaluation-execution.md) | One runner compares code, workflows and agents on the same cases, with a limit on model calls. |
| [0033 Compatible library assembly identities](0033-compatible-library-assembly-identities.md) | Every Gloaming assembly keeps version 1.0.0.0, so that stored type names stay valid. |
| [0034 Durable JSON and text admission](0034-durable-json-admission.md) | One rule for which JSON and text Gloaming accepts, the same on every database; each store sets its own size budget. |
| [0035 Release pipeline](0035-release-pipeline.md) | Validate once on the release PR; merging tags a draft release, packs and smokes the tag, publishes from an isolated job after the maintainer's approval, fails closed on an already-published version, then publishes the release. |
| [0037 Start public distribution at 0.1.0](0037-pre-1.0-distribution.md) | Public versions start at 0.1.0; a release before 1.0 may change stored formats; the application patterns install from a release tag. |
| [0039 Test suites and CI layers](0039-test-suites-and-ci-layers.md) | Suite selection by project name; a caller of the shared CI workflow with one required check, every suite on every pull request and on `main`; the [test strategy](../../tests/STRATEGY.md) says which suffix and name a suite gets. |
| [0041 PostgreSQL tenant row security scope](0041-postgres-tenant-row-security-scope.md) | PostgreSQL row security takes the tenant from the transaction; opt-in reads without one, a transaction shared by two contexts, policies deployed from the EF model, and logins for work across tenants. |
| [0049 Package boundaries without friend access](0049-package-boundaries-without-friend-access.md) | Packages share code only as public API; no friend access, linked source or copies; what counts as a core, utility, adapter or vendor package. |
| [0050 Messaging storage seam](0050-messaging-storage-seam.md) | Messaging writes with SQL on the caller's transaction, one storage package per database over shared base classes, with EF as a thin adapter; no provider interface. |
| [0051 Persistence model](0051-persistence-model.md) | Gloaming writes its own rows with SQL, and through EF only rows of the consumer's model; the list of operations that own a transaction; the consumer owns every schema. |
| [0052 Storage verification](0052-storage-verification.md) | One call compares live tables with the DDL text and changes nothing; the application decides when to make it. |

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
