# Transactional audit contract

[Package setup and usage](../Gloaming.Auditing.EntityFrameworkCore/README.md) describes independent adoption.

## Native lifecycle

1. Consumer creates the scope/context, trusts attribution, authorizes work and begins its
   native EF transaction. For an inbox handler, the processing step's caller has already begun
   it through the context, for example with `EfMessaging.ProcessInTransactionAsync`.
2. Consumer explicitly constructs AuditEntry, directly or through its own contextual wrapper.
   Validation and [Details admission](#details-admission) finish before Stage tracks a provided
   AuditRecord. No clock, identity, tenant or classification fallback.
3. Stage associates that row object with its exact context lease and native transaction.
   Register `AddAuditValidation` and install the save coordinator as documented in the package
   setup. Its guard validates added row/envelope/transaction
   association and reject modified/deleted tracked audits. For an `Unchanged` staged row, while
   its original transaction is current, the guard reads the stored row by key in that transaction
   and rejects a missing row or a mapped value that differs from the tracked one. EF acceptance
   and a successful save later undone by a savepoint rollback do not establish persistence.
   Unstaged `Unchanged` query results are not checked.
4. Consumer saves once or several times in the original transaction, then commits explicitly.
   Disposal never commits. Once EF no longer has that transaction current (it committed, rolled
   back or disposed it), a later save of the same context neither reads nor rejects the audits
   it saved, so the context can run the next operation. A staged audit that no save reached
   still rejects that later save; recovery uses a fresh context.
   A failed participant or cancellation rolls back business effects and audit; recovery uses
   a fresh operation/context. Consumer code owns retry and ambiguous commit reconciliation.

EF supplies atomicity within one owning transaction. Validation strengthens the supported
tracked-write protocol; it does not authorize arbitrary SQL or enforce all product policy.
Do not use a DbContext concurrently, rebind actor/tenant within an operation, or nest/replace
the transaction around staged entries. Sharing a connection across modules needs separate
proof and is not supported by this capability.

## Details admission

The AuditEntry constructor admits Details with
[`JsonAdmission`](../../Gloaming.Json/README.md#admission-rule), the rule that message envelopes
and event store appends apply: at most 64 nested JSON containers and 1 MiB (1,048,576 bytes)
of canonical JSON, counted as PostgreSQL renders the stored JSONB value, only values JSONB can
store, and no object that repeats a property name, which JSONB would collapse to its last
value. The limits hold even when the producer's parser or serializer allowed more; they are
fixed, not options.
A violation throws `JsonException` before the entry exists, so nothing is staged and the
owning transaction is unaffected. JSON `null` and undefined values remain argument errors.
The entry keeps an owned copy with the original JSON text.

The constructor also admits its source, action, subject type, subject key, outcome, reason code
and tenant key with [`TextAdmission`](../../Gloaming.Json/README.md#text-admission), the rule
message envelopes apply: at most 256 UTF-16 code units each, with no NUL character or unpaired
surrogate, which PostgreSQL text cannot store. A violation throws `ArgumentException` naming the
parameter before the entry exists, instead of failing the owning transaction's save with a
storage error. Three admitted values fit the subject-timeline index entry. Actor and initiator
keys come from `ActorId` values and are not checked by this rule.

Admission bounds what every later read of the row materializes. It does not decide which
fields are safe to retain; consumers still classify and minimize details. Rows written through
native SQL or other sessions are not admitted, and stored rows are not re-admitted when read.
See [ADR 0045](../../../docs/adr/0045-audit-details-admission.md) and
[ADR 0048](../../../docs/adr/0048-envelope-payload-admission.md).

## Consumer-owned selection and policy

Sales explicitly audits accepted profile version changes, requires an established Human actor
and excludes name/address content. Its scoped SalesAudit wrapper gathers established actor/tenant,
clock and UUIDv7. Its native transaction contains both customer and address changes plus audit. HTTP authentication, admission and antiforgery stay native consumer
wiring; direct calls still need caller-owned authorization.

Inventory explicitly audits accepted inbox stock issues under its receiver-selected System
actor. Its incoming wire contract has no trusted initiator, so initiator remains absent.
Its scoped InventoryAudit wrapper gathers established actor/tenant, clock and UUIDv7; the
business call supplies stock identity, version and quantity. It needs no message or Activity
context.
The processing step's transaction covers header/facts/inline state/audit/reply/completion.
Refusal replies, duplicate delivery, ordinary direct commands, seeds and replay do not gain
automatic accepted-change auditing.

The standalone proof consumer chooses a custom schema/table/ID column, tenantless attribution,
optional initiator and plain business rows. It creates disposable proof databases with native
EnsureCreated; the module consumers apply their checked-in migrations.

SubjectKey is the optional item/aggregate identity; null allows a global/subject-wide event.
ConfigureAudit supplies the native tenant/type/item/time/ID index by default as
ix_audit_subject_timeline. Consumers can rename or
replace it with native EF configuration.
Read permission and tenant visibility remain consumer policy; there is no timeline service.
PostgreSQL consumers select Details JSONB with native HasColumnType("jsonb"); SQL Server and
SQLite consumers map it as text with a value converter.
Relational mapping returns editable native builders and requires explicit
provider configuration. Named V1 payload records keep schema
version selection in each wrapper, beside the payload fields; callers provide business values.

The finite broker journey displays the committed action, actor and reply identity. Audit
contains no correlation, causation or trace IDs. Existing messaging metadata remains in its
wire/inbox/outbox envelopes; tracing propagation/export are separate capabilities.

Consumers decide which changes must be audited, permitted actors, action/outcome/reason names,
sensitive fields, detail evolution, query access, indexes, database grants and retention.
Tracked delete rejection means privileged retention needs an explicitly authorized native
maintenance path; it is not a library retention policy. Native queries materialize AuditRecord
for consumer inspection, with no library query/authorization facade. Consumers validating
untrusted persisted data must check enum/key consistency before using it as application state.

## Deferred capabilities and required evidence

| Capability | Separate proof needed |
| --- | --- |
| Denial audit | Explicit failure/availability semantics and whether denial itself must be durable before returning. Accepted-change rollback does not settle this. |
| Required auditing of every operation | Concrete consumer policy and completeness enforcement. The library cannot infer audit selection from tracked entities. |
| Initiator propagation | Trusted producer mapping and schema evolution, preserving executing worker identity. Correlation/causation is not an actor. |
| Retention/query/export | Consumer visibility and retention policy, operational failure/restart and privileged database access. |
| Tamper evidence | Defined threat model, database roles, integrity format/key management and independent verification. Tracked immutability is narrower. |
| Other database providers | Actual provider JSON/time mapping, transaction/completion semantics, migrations and fault tests. |
| Cross-module atomicity | Named workflow with shared native connection/enlistment/commit/failure proofs. |
