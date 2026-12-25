# 0011: Explicit audit participation in the owning native transaction

Date: 2026-10-09. Status: Implemented.

Use an independently adoptable `Gloaming.Auditing.EntityFrameworkCore` package. Consumers
explicitly construct AuditEntry and call typed IAudit<TDbContext>.Stage within the native
transaction that owns the selected business effect. The library captures owned JSON and
immutable ActorIdentity attribution, maps one provided row and keeps it to its staging transaction,
without edits or deletes, in a save guard that the consumer registers and the save coordinator runs.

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

The guard cannot detect omitted Stage calls or protect raw/bulk SQL, so consumer workflows
prove required participation with independent test-only deferred commit constraints. Privileged
retention and database grants remain separate consumer concerns.

Consumer-owned scoped wrappers gather established attribution/tenant, generated entry ID
and clock. Correlation, causation and trace IDs remain separate diagnostic metadata rather than
required business-audit fields. Audit wrappers need neither Activity nor incoming message context.
Nullable SubjectKey permits entries without an individual item/aggregate; SubjectType remains
meaningful. ConfigureAudit includes a native item-timeline index, with customization left to the
consumer. Payload records and schema identities live in consumer wrappers.
TenantKey is optional.

The Wholesale Sales and Access modules exercise the capability, alongside an
ordinary tenantless independent EF consumer. The save coordinator validates staged
audit without automatically choosing business changes. No auditing middleware, shared transaction
runtime or template preset is supplied. The guard is proven on PostgreSQL, SQL Server and SQLite
([database support](../compatibility.md#database-support)); any further provider needs its own
proof before it is claimed. Denial audit, initiator propagation, tamper evidence and
retention/query services are outside this decision.

## What the save guard refuses

The guard refuses exactly two things:

- a tracked audit that is modified or deleted;
- an unsaved audit when the active transaction is not the one that staged it.

It reads tracked state only and never queries the database. Each staged row holds a reference to
the EF transaction that staged it, and the guard compares that reference with the context's current
transaction. A transaction that ended underneath EF's wrapper counts as ended. A saved audit is not
checked, so a context that saved one can run another operation.

The event store registers no save guard, because one would protect only against the consumer's own
code ([0034](0034-durable-json-admission.md)). The same is true of the first refusal. Audit keeps
it because it is what an audit trail promises: application code does not quietly edit it through
EF.

The second refusal protects against more than the consumer's own code in its own transaction. The
trigger can be a lost database session: EF's retry runs the operation again on the same context,
which still tracks the audit of the failed attempt. The write lands in another transaction, or in
none. Without the refusal the retry commits two audits for one change, and a context that is used
again after a rollback stores an audit whose change was never saved. That breaks the promise that an
entry commits or rolls back with its change.

The guard doesn't check that an added audit came from `Stage` or still equals the staged entry. Only
the consumer's own code in its own transaction could cause either.

### Rejected alternatives

- **Reading saved audits back before each later save,** to notice that a savepoint rollback undid
  one or that EF accepted one without saving it (a premature `AcceptAllChanges`). Both are the
  consumer's own code in its own transaction. The read needs a `SELECT` grant that a role which only
  writes audits doesn't have, and it costs one query per saved audit per later save. Comparing the
  stored columns as well would turn a legal column type, such as `datetimeoffset(3)` or a rounded
  `numeric`, into a failure of every later save in the transaction.
- **A public API for capabilities that stage rows,** in `Gloaming.EntityFrameworkCore`, with a pinned
  transaction, a failure latch and stored reads. No other capability needs it: Messaging and command
  receipts write their rows with SQL on the caller's transaction ([0051](0051-persistence-model.md)),
  the event store registers no save guard, and the agent and conversation stores save their row at once
  on a context of their own. Audit needs only the check of the current transaction. Other EF
  packages need that check too, so it is `CallerTransaction` in `Gloaming.EntityFrameworkCore`
  ([0049](0049-package-boundaries-without-friend-access.md)).

The [package README](../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md)
states the supported composition, errors and limits.
