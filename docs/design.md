# Library and application design

Gloaming is the primary product: independently selectable .NET libraries for native APIs
and workers. Consumers retain application composition and business authority. This guide
records cross-family ownership; each family's package READMEs and guides define its current
public contracts, setup and limitations.

See [library design conventions](conventions/library-design.md) for new capabilities,
[architecture decisions](adr/README.md) for accepted trade-offs, and the
[test map](../tests/README.md) for executable proof owners.
[Modular monolith patterns](../modular-monolith-patterns/README.md) describe how a consuming
application applies these boundaries.

## Library boundaries

The [library design conventions](conventions/library-design.md) define what "library, not
framework" means for Gloaming, what the consumer owns, and the
[library test](conventions/library-design.md#library-test) every new capability and guard must
pass. Each concern below states its current contract and boundary.

| Concern | Current contract and boundary |
| --- | --- |
| Actor and tenant context | [ActorIdentity](../src/Gloaming.ActorIdentity/README.md) and [Tenancy](../src/Gloaming.Tenancy/README.md) are independent. Context attributes work; it grants no authority. Authentication, identity mapping, admission and permissions stay consumer-owned. |
| HTTP establishment | The actor adapter wraps native policy evaluation after scheme-specific authentication. Tenancy resolves after native authorization and actor completion, before endpoint work. Native authorization handlers cannot assume established tenancy. See [actor setup](../src/Gloaming.ActorIdentity/Gloaming.ActorIdentity.AspNetCore/README.md) and [tenancy setup](../src/Gloaming.Tenancy/Gloaming.Tenancy.AspNetCore/README.md). |
| Tenant ownership | [Ownership filtering and protected saves](../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore/README.md) cover the documented ordinary single-table model. Same-tenant relationships and business concurrency remain native consumer mappings. Optional PostgreSQL RLS also requires deployed policies, restricted credentials and a caller-owned transaction for protected writes; protected reads need one too unless the context opts in to connection scope. |
| Save preparation | The [save coordinator](../src/Gloaming.EntityFrameworkCore/README.md), installed per context, orders selected preparation/change detection/validation through native saving and fails closed on an unregistered capability. It is the only place Gloaming takes part in a save; no middleware silently commits. Raw SQL/bulk paths need their own enforcement. |
| Logical command receipts | [CommandReceipts](../src/Gloaming.CommandReceipts/README.md) serializes cooperating attempts and inserts immutable results on the caller's PostgreSQL, SQL Server or SQLite transaction, from EF or plain ADO.NET. The caller owns admission, logical identity, comparison/reader semantics, schema and migrations. An application with EF can create and alter the table through an optional mapping for [PostgreSQL](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md), [SQL Server](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer/README.md) or [SQLite](../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite/README.md); the DDL text stays the reference. Retain for module lifetime; explicit removal ends protection. No serializer, handler runtime or automatic expiry is selected. |
| Local facts and reactions | [EventReactions](../src/Gloaming.EventReactions/docs/local-dispatch.md) provides explicit sources, ordered bounded waves and typed reactions. The caller owns the transaction and save/commit; complex dependency ordering belongs in explicit application orchestration. Replay emits no historical external effects. |
| Event payloads and history | [Events](../src/Gloaming.Events/README.md) supplies independent JSON identity/upcasting and range validation. Consumers own payload semantics, queries, temporal selection and reader-before-writer rollout. Range integrity alone does not certify excluded rows or a database snapshot. |
| Event-sourced writes and repair | [EventSourcing](../src/Gloaming.EventSourcing/README.md) stages append plus one required inline aggregate. Ordinary loads never repair. Full replay is explicit maintenance; the separately selected committed feed, on PostgreSQL or SQLite, owns trigger capture into one canonical envelope, bounded secondary projection turns and conditional generation cutover. |
| Durable JSON admission | [Json](../src/Gloaming.Json/README.md) bounds a JSON value's depth, keeps it to what PostgreSQL JSONB can store and bounds how much longer its numbers render, and returns an owned copy; each store bounds the value's size. Messaging envelopes, event store appends and audit entries apply it; other writers to the same tables apply it explicitly. Its text rule bounds identity text to 256 UTF-16 code units that PostgreSQL text can store; message envelopes, contribution names and audit entries apply it. It depends on no other Gloaming package. |
| Accepted-change audit | [Auditing](../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md) stages explicitly selected attribution and JSON in the owning transaction. Business selection, action vocabulary, visibility and retention remain consumer policy. Native PostgreSQL JSONB configuration needs no separate adapter package. |
| Durable delivery | [Messaging](../src/Gloaming.Messaging/README.md) separates retained intake, bounded local processing and external publication. Its [PostgreSQL](../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md) and [SQL Server](../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md) storage uses ADO.NET with EF or the plain driver and publishes DDL for consumer-owned migrations; [SQLite storage](../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md) does the same under SQLite's single writer. An application with EF can instead create and alter these tables through an optional mapping for [PostgreSQL](../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md), [SQL Server](../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.SqlServer/README.md) or [SQLite](../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md); the DDL text stays the reference. Consumer transport adapters acknowledge after intake commit. Outbox lease fencing protects database completion; it cannot ensure external exactly-once effects. |
| Storage verification | [StorageVerification](../src/Gloaming.StorageVerification/README.md) compares a live table with the one that a storage package's DDL text creates, and changes nothing. One call verifies everything that an application registered: the tables of Messaging and CommandReceipts on PostgreSQL, SQL Server and SQLite, and deployed tenant row security. The application chooses when to make the call; nothing runs it. See [ADR 0052](adr/0052-storage-verification.md). |
| Finite due-time work | [Due intents](../src/Gloaming.Messaging/docs/due-intents.md) retain occurrence identity and its original envelope, with locked suppression and bounded same-transaction outbox handoff. Consumers own clock/cutoff, source relevance/generations, admission, the transaction and polling. Scope is independent of optional envelope tenancy. |
| Recurring work | Optional [recurrence](../src/Gloaming.Messaging/docs/recurrence.md) retains immutable calendar generations and bounded forward progress, staging finite occurrences in the same native transaction. Consumers own verified calendar inputs, current-generation relevance and workers. |
| Entity work exclusion | The [native application recipe](../modular-monolith-patterns/references/entity-work.md) takes a transaction advisory lock on a namespaced complete consumer key. No new reusable mechanism, FIFO guarantee or authority model is introduced. |
| Parallel contributions | [Technical contribution sets](../src/Gloaming.Messaging/docs/contributions.md) retain named content and one completion/timeout notice atomically. Consumers select participants/count and own authorization, business quorum/acceptance, relevance, readers and native transaction ownership. |
| Durable continuations | [Workflows](../src/Gloaming.Messaging/docs/workflows.md) retain input/progress, invoke the saved continuation and write the progress and at most one next request on the caller's transaction. The PostgreSQL, SQL Server and SQLite Messaging packages store them without EF. Consumer methods own branching and compensation; admission, commit and delivery remain explicit. No human-assignment model, scheduler or general replay engine is supplied. |

## Operation and transaction ownership

Actor, initiator and tenant remain immutable throughout one operation. Anonymous and tenantless
execution are deliberate independent choices, distinct from missing context. Keys are opaque,
compared ordinally and canonicalized by the consumer. Context segments publish independently;
the host finishes all required establishment before invoking a capability and disposes the
scope if establishment fails. A worker establishes a fresh scope per operation.
See [ADR 0001](adr/0001-opaque-operation-identities.md) and the
[native composition recipe](../src/Gloaming.Tenancy/README.md#actor-and-tenant-in-one-operation).

Most operations stage or write work for caller-owned save/commit. The outbox and inbox roles
take the caller's transaction, including the inbox processing step, which locks one delivery,
runs its handler after a savepoint and records completion or failure for the caller to commit.
A few operations own their transaction: the outbox dispatcher, on a connection the caller opened;
the inbox worker, the EF projection runner and the aggregate regenerator, each in fresh scopes; the
deployment of row security; and each storage verification, row security's own verifier included.
[ADR 0051](adr/0051-persistence-model.md#operations-that-own-a-transaction) lists them.
These selected protocols do not introduce a universal unit of work. Follow their exact
rollback, cancellation, uncertain-commit and cleanup contracts:
[inbox](../src/Gloaming.Messaging/docs/inbox.md),
[failure recovery](../src/Gloaming.Messaging/docs/inbox-recovery.md),
[outbox dispatch](../src/Gloaming.Messaging/docs/outbox.md#dispatch),
[outbox recovery](../src/Gloaming.Messaging/docs/outbox-recovery.md) and
[regeneration](../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#complete-regeneration-operations).

Native transaction ownership includes failure recovery: dispose failed state and retry a
fresh decision only where supported. Independent module commits and compensating messages
provide different guarantees from a shared database transaction. Cross-context shared
transaction composition needs its own proof; in-process calls alone do not survive process death.

## Dependencies and optional execution

The optional [evaluation runner](../src/Gloaming.Evaluations/README.md) compares consumer-owned
typed cases across ordinary code, agents, workflows and recorded outputs. It uses native
Microsoft metrics without MAF, EF or a provider dependency. Consumers own rubrics, clients,
fresh application scopes, acceptance thresholds and report disclosure; the runner owns finite
matrix execution, strict metric completeness, cooperative lifecycle and wrapped actual-call
caps. See [ADR 0032](adr/0032-typed-evaluation-execution.md) for the decision.

[Native agent persistence](../src/Gloaming.Agents/README.md) optionally integrates MAF's own
checkpoint/history interfaces. The independent
[Conversations family](../src/Gloaming.Conversations/README.md) retains visible transcripts of
generic consumer payloads without a MAF dependency. Context snapshots, native checkpoints, visible
entries and the business-selected head compose in a caller-owned transaction, or the agent stores
commit each write by themselves; graph definitions,
admission, model calls and external-effect recovery remain consumer responsibilities. Existing core
packages acquire no AI dependencies. See [ADR 0031](adr/0031-native-agent-persistence.md) for the
decision.

A family's package READMEs, with the guides under its `docs/` where it has them, form its
contract. A package README specifies setup, explicit integration steps, errors and unsupported
configuration; XML documentation, which the build requires for every public type and member,
specifies each public type.
Copying or referencing one package does not automatically install another family's context or
policy; consumers keep DI lifetimes, host wiring and native dependency selection visible.
Support is claimed only for behavior with executable contract proofs.

Select only the documented package closure. ActorIdentity and Tenancy cores are independent
and package-free. Tenant ownership requires neither core. Event sourcing needs
no messaging; state-stored modules need no event-sourcing types. Technical libraries reference
no sample Contracts. Code that packages share must be public API in the lowest package that
owns it, and packages grant internal access only to their own test assemblies
([ADR 0049](adr/0049-package-boundaries-without-friend-access.md)). Guarantees on PostgreSQL,
SQL Server, SQLite and RabbitMQ have proofs on the real provider; the
[database support table](compatibility.md#database-support) states what is proven on each
database. Those results do not certify another provider or transport. The
[native Kafka application recipe](../modular-monolith-patterns/references/kafka.md) links the Delivery
sample's compiled Kafka adapters over the same inbox/outbox interfaces, proven against a real
broker; it adds no Kafka runtime or general transport matrix.

Callable messaging persistence/delivery remains usable without Hosting abstractions. The
explicit [hosting package](../src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md)
adds sequential polling, fresh scopes and fault supervision over a connection or transaction
source the consumer registers. Consumers may write native
workers around the same operations. The optional
[RabbitMQ package](../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md)
owns native acquired resources and setup/cleanup phases, and maps message envelopes to AMQP
properties and back; transport topology, acceptance,
terminal-session recovery and external process restart remain consumer choices.

Libraries expose native logging, activities and meters. Hosts own SDK/exporter configuration,
sampling, readiness and alert policy; subscribe with native APIs. Aspire/AppHost and
ServiceDefaults belong to consumers and test composition, not the library runtime.
See [messaging observability](../src/Gloaming.Messaging/docs/observability.md).

## Samples, adoption and evidence

[Wholesale](../samples/Wholesale/README.md) is a three-module reference application: Access,
Sales and Inventory. It is a composition suite and a worked sample,
[not a template](conventions/library-design.md#wholesale-is-not-a-template). Each module owns its implementation, Contracts and persistence. Its
Organization/user/membership lifecycle, draft permissions, stock rules, RLS roles and
operational commands are sample policy. They do not prescribe every adopter's project graph.
Wholesale's tests prove families working together in one application or protect that sample
policy; a guarantee of one family alone is proven in that family's suite.
See [why Access is application code](../samples/Wholesale/modules/Access/README.md#why-access-is-application-code)
and the [module boundaries](../samples/Wholesale/modules/README.md#boundaries).

Family examples demonstrate focused public-interface adoption. Fault-injection and process
hosts are test-owned. The [repository workflow](conventions/repository.md#validation-and-compatibility)
states what pre-1.0 stored formats mean for tests and sample migrations.

[Modular monolith patterns](../modular-monolith-patterns/README.md) provide document-driven
application initialization and module tasks. They define a preferred consumer layout without
adding a mandatory library runtime or configurable source generator.

The [local package workflow](development.md#package-candidates-and-smoke) supports ordinary NuGet consumption
during development. Package smoke, provider, process and runtime tests verify different
boundaries; see the owning test commands and contracts.
