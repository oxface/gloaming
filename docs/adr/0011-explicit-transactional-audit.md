# 0011: Explicit audit participation in the owning native transaction

Date: 2026-10-09. Status: Implemented.

Use an independently adoptable `Gloaming.Auditing.EntityFrameworkCore` package. Consumers
explicitly construct AuditEntry and call typed IAudit<TDbContext>.Stage within the native
transaction that owns the selected business effect. The library captures owned JSON and
immutable ActorIdentity attribution, maps one provided row and validates exact context/
transaction association in a save guard that the consumer registers and the save coordinator runs.

Native EF owns atomicity; the library does not create transactions, save, commit, retry or
publish. Consumer code decides which accepted change requires audit and supplies trusted
actor/optional initiator, exact opaque identifiers, observation time and classified details.
There is no actor-context, clock, tenancy or authorization fallback. Business outcome/reason
vocabulary, sensitive disclosure, query visibility and retention remain consumer-owned.

Reuse existing ActorIdentity values to preserve Human/System/Anonymous distinction and
optional initiator without an audit-specific identity model. The package depends on that core,
`Gloaming.Json` for text and details admission, the Gloaming.EntityFrameworkCore save coordinator
and EF Relational. Native DI wiring belongs to consumers. PostgreSQL consumers select JSONB with
native EF mapping; no separate provider convenience package is required.

The guard binds each staged row to its staged envelope and transaction and rejects tracked
edits/deletes. It cannot detect omitted Stage calls or protect raw/bulk SQL, so consumer workflows
prove required participation with independent test-only deferred commit constraints. Privileged
retention and database grants remain separate consumer concerns. The shared staged-participation
mechanics the guard uses are decided in [0047](0047-shared-staged-participation.md).

Consumer-owned scoped wrappers gather established attribution/tenant, generated entry ID
and clock. Correlation, causation and trace IDs remain separate diagnostic metadata rather than
required business-audit fields. Audit wrappers need neither Activity nor incoming message context.
Nullable SubjectKey permits entries without an individual item/aggregate; SubjectType remains
meaningful. ConfigureAudit includes a native item-timeline index, with customization left to the
consumer. Payload records and schema identities live in consumer wrappers.
TenantKey is optional.

The Wholesale Sales, Inventory and Access modules exercise the capability, alongside an
ordinary tenantless independent EF consumer. The save coordinator validates staged
audit without automatically choosing business changes. No auditing middleware, shared transaction
runtime or template preset is supplied. The guard is proven on PostgreSQL, SQL Server and SQLite
([database support](../compatibility.md#database-support)); any further provider needs its own
proof before it is claimed. Denial audit, initiator propagation, tamper evidence and
retention/query services are outside this decision.

The [package README](../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md)
states the supported composition, errors and limits.
