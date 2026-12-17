# Architecture decisions

These records explain accepted architectural choices. Family-local contracts define current
public interfaces, setup and supported limits.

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

| Decision | Owning boundary |
| --- | --- |
| [0001 Opaque operation identities](0001-opaque-operation-identities.md) | Consumer-owned keys; independent attribution and tenancy. |
| [0002 Native HTTP actor establishment](0002-explicit-http-actor-establishment.md) | Effective native policy principal and explicit mapping. |
| [0003 Access admission](0003-access-registry-and-operation-admission.md) | Sample registry and operation-time membership policy. |
| [0004 Module Contracts](0004-module-contracts-and-native-composition.md) | Sample business-call isolation and native host composition. |
| [0005 Aggregate write contract](0005-aggregate-write-contract-and-native-append.md) | Package-free bookkeeping; original prepared append surface superseded by 0008. |
| [0006 Required inline aggregate](0006-transactional-main-inline-state.md) | Same-transaction event/header/main-state participation. |
| [0008 Native optimistic rebuilding](0008-native-optimistic-aggregate-rebuilding.md) | Direct staging, header stamps and separate full replay that saves inside the caller's transaction; replaces cooperative pre-read admission. |
| [0009 Transactional outbox](0009-module-owned-transactional-outbox.md) | Caller-owned intent and separately fenced publication. |
| [0010 Durable inbox](0010-durable-inbox-local-processing.md) | Retained intake and bounded local processing; failure path refined by 0018. |
| [0011 Explicit audit](0011-explicit-transactional-audit.md) | Selected accepted-change participation; native provider configuration. |
| [0012 Diagnostic context](0012-durable-diagnostic-context-and-native-telemetry.md) | Retained W3C context and native host telemetry subscriptions; public attempt instrumentation for transports and providers replaced the PostgreSQL assembly's friend access (0049). |
| [0014 Durable continuations](0014-bounded-durable-continuations.md) | Saved methods plus atomic request progress, in one optional EF package. |
| [0016 Local reactions](0016-local-domain-event-dispatch.md) | Composable capture, explicit source selection and bounded waves. |
| [0017 Explicit regeneration](0017-explicit-aggregate-regeneration-execution.md) | Deliberately delegated attempt scopes/transactions and narrow retry outcomes. |
| [0018 Inbox failure accounting](0018-serialized-inbox-failure-recovery.md) | Surviving row lock/savepoint, conditional retry and fault supervision. |
| [0019 Outbox dead letters](0019-lease-fenced-outbox-dead-letters.md) | Lease-fenced accounting/completion and operator retry. |
| [0020 Receipt generations](0020-inbox-expiry-and-receipt-generations.md) | Explicit expiry ends evidence; old operator authority cannot match a new receipt. |
| [0021 Native RabbitMQ session](0021-optional-rabbitmq-session-lifecycle.md) | Optional resource/setup/cleanup ownership; consumer transport/restart policy. |
| [0023 Logical command receipts](0023-logical-command-receipts.md) | Explicit full-key serialization and retained results on the caller's transaction, on PostgreSQL, SQL Server and SQLite; module-lifetime evidence. |
| [0024 Finite due-time intents](0024-finite-due-intent-handoff.md) | Retained occurrence identity, locked suppression and atomic bounded outbox handoff; consumer clock and business policy. |
| [0025 Bounded recurring intents](0025-bounded-recurring-intents.md) | Optional retained generation/progress and forward calendar evaluation; explicit missed choices and atomic finite staging. |
| [0026 Native entity-work exclusion](0026-native-entity-work-exclusion.md) | Ordinary transaction advisory locks and a full-key consumer protocol; an untested example and no new wrapper or FIFO guarantee. |
| [0027 Technical contribution completion](0027-technical-contribution-completion.md) | Retained named content, consumer-selected technical count and one atomic completion/timeout notice; business acceptance remains consumer-owned. |
| [0028 Committed feed and projection generations](0028-committed-feed-and-projection-generations.md) | Explicit serialized capture, bounded transactional secondary projections and fenced generation selection; consumer source/output/deployment policy. |
| [0030 Native Kafka adapters](0030-native-kafka-delivery-recipe.md) | Existing inbox/outbox interfaces, native clients and sequential commit-before-offset intake; a compiled sample adapter pair with real-broker proofs, consumer policy and no new library mechanism. |
| [0031 Native agent persistence](0031-native-agent-persistence.md) | Native MAF checkpoints and history, optional visible transcripts and caller-owned transactions, which the checkpoint and history stores also run without; each checkpoint and history snapshot has a byte budget. |
| [0032 Typed evaluations](0032-typed-evaluation-execution.md) | Independent execution targets, native metrics and bounded attempt execution. |
| [0033 Compatible library assembly identities](0033-compatible-library-assembly-identities.md) | Stable CLR binding identity, independent package versions and retained-reader obligations. |
| [0034 Durable JSON depth](0034-durable-json-depth.md) | Admission and technical wrappers agree with retained readers; native feeds enforce independent byte and depth budgets. |
| [0035 Native package delivery](0035-native-package-delivery.md) | Native pack/publish tools and same-run artifact handoff; 0038 supersedes post-merge NuGet qualification before tagging. |
| [0036 Isolated release authority](0036-isolated-release-authority.md) | Separate runners keep consumer execution away from publishing identity. |
| [0037 Pre-1.0 distribution](0037-pre-1.0-distribution.md) | The NuGet train starts at 0.1.0; consumers copy the application patterns from a release tag. |
| [0038 Publish on release PR merge](0038-publish-on-release-merge.md) | Full validation once on the release PR; merging tags drafts, publishes from the tag, then publishes the GitHub Release; an already-published version fails the run. |
| [0039 Test suites and CI layers](0039-test-suites-and-ci-layers.md) | Suite selection by project name and validation workflows; suites are named `<Family>[Area].<Suite>`; each Fast project shares at most one PostgreSQL container and declares each fixture type once. |
| [0040 Canonical message payload budget](0040-canonical-message-payload-budget.md) | Envelope admission bounds the PostgreSQL JSONB rendering at 1 MiB before intake and staging write it; readback admission is a consistency check after the read; no retained-data migration pre-1.0. |
| [0041 PostgreSQL tenant row security scope](0041-postgres-tenant-row-security-scope.md) | Transaction-local default retained; opt-in connection reads and same-tenant adoption bound to an observed owner transaction; `uuid` ownership, policy-only tables, policy deployment from the model with a deployed-policy verifier, and tenantless lanes with exempt-role policies; no core Tenancy change. |
| [0042 Event payload admission](0042-event-payload-admission.md) | Event store append and the required-inline-state save guard apply the message depth and 1 MiB canonical budget before writing, so the payloads they admit fit the committed feed's depth bound; feed pages over them need a byte limit above 1 MiB; no new event-store API. Amended: repeated property names are rejected (0048). |
| [0043 Unreadable retained envelopes](0043-unreadable-retained-envelope-recovery.md) | The inbox, and the outbox under its lease fence, dead-letter a row they cannot rebuild with `materialization-failed`; due handoff skips invalid candidates and supports suppression by key. Contribution and recurrence generations stay outside recovery; unreadable contribution-set definitions, contributions and recurrence progress fail with `InvalidDataException`. |
| [0044 JSON admission package](0044-json-admission-package.md) | One public `JsonAdmission`, and since 0046 `TextAdmission`, in a dependency-free `Gloaming.Json` package, referenced by Messaging, event storage and audit; library packages do not share linked source. 0049 withdraws deliberate duplication. |
| [0045 Audit details admission](0045-audit-details-admission.md) | `AuditEntry` admits `Details` with the shared depth and 1 MiB canonical budget, and its text with the shared text rule, before staging; no audit options or retained-data migration. Amended: repeated property names are rejected (0048). |
| [0046 PostgreSQL-storable message admission](0046-postgresql-storable-message-admission.md) | Admission rejects numbers and string escapes JSONB cannot store, and envelope text longer than 256 UTF-16 code units or with NUL or an unpaired surrogate; unusable trace context is omitted, not rejected. |
| [0047 Shared staged participation](0047-shared-staged-participation.md) | Implemented: one public extension API for capability authors in `Gloaming.EntityFrameworkCore` for lease, transaction pin, latch and stored verification, with no friend access (0049), exact-version pins or release checks; capabilities keep proposals, rules and messages. The outbox and inbox stage nothing; they write with SQL on the caller's transaction (0050). All steps are in effect: 1 (0049's architecture test), 2 (the Messaging pilot: due intents, contributions and recurrence in `Gloaming.EntityFrameworkCore.CapabilityAuthoring`), 3 (command receipts, which later left the API for the caller's ADO.NET transaction under 0050), 4 (Workflows), 5 (event-sourcing maintenance, which later left the API: its rebuild saves its own repair) and 6 (audit, on the direct stored reads `StoredParticipants`); the narrower `StoredRead.KeyAndGenerated` read has no user. An amendment makes every transaction requirement, and the audit guard through `ParticipationTransactions.Current`, reject a native transaction committed, rolled back or disposed underneath EF's wrapper. |
| [0048 Envelope payload admission](0048-envelope-payload-admission.md) | One `JsonAdmission` rule with no option: every caller, including messages, contributions, event appends, the event save guard and audit details, rejects repeated property names; wrapper readers derive their depth from `JsonAdmission.MaximumDepth`. |
| [0049 Package boundaries without friend access](0049-package-boundaries-without-friend-access.md) | Shipped packages grant `InternalsVisibleTo` only to their own test assemblies; shared code is public API in the lowest owning package, moves into its one user, or the packages merge; no shared source or copies. No friend access or copy remains. |
| [0050 Messaging storage seam](0050-messaging-storage-seam.md) | Accepted: Messaging contracts in `Gloaming.Messaging` keyed by an unconstrained store type and run on the caller's transaction or connection; one ADO.NET storage package per database (PostgreSQL, SQL Server, SQLite), a thin EF adapter and EF-free Hosting; no provider interface or save guard for the Messaging tables. Implemented: command receipts, the ADO.NET pass over RLS and the event feed, the contract moves with EF-free Hosting, PostgreSQL and SQL Server messaging storage without EF mappings, the Messaging EF adapter on both, and the provider-neutral EF suites outside Messaging on all three databases. Pending: SQLite messaging storage and Messaging.Workflows off PostgreSQL. |

Gaps in the numbering are retired records.
