# Gloaming.Auditing.EntityFrameworkCore

`IAudit<TDbContext>.Stage(AuditEntry)` captures an explicitly selected audit in the same
typed native EF context and active transaction as its business change. It performs no I/O,
save, commit, retry or publication. `EfAudit<TDbContext>` supplies the implementation.

Dependencies are `Gloaming.ActorIdentity`, `Gloaming.EntityFrameworkCore`, `Gloaming.Json` and
native EF Relational.
No runtime context/accessor, clock, tenant, codec, provider, host or bus is resolved by the
library. ActorContext is an explicitly supplied immutable value, not an authorization rule.

ConfigureAudit declares the audit model requirement for the
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md). Register
AddAuditValidation<TDbContext>() and install ConfigureGloamingCapabilities<TDbContext>(provider) in
native scoped options. It runs audit validation after preparation. Audit staging still requires its existing explicit transaction and actor values.

## Consumer setup

Register the concrete owning DbContext using your native provider and your native scoped DI:

```csharp
services.AddScoped<IAudit<AppDbContext>, EfAudit<AppDbContext>>();
```

Use `ConfigureAudit` in that context's `OnModelCreating`, with explicit schema/table choices.
The returned native builder is editable; provide provider JSON mapping explicitly.
For PostgreSQL:

```csharp
var audit = modelBuilder.ConfigureAudit("operations", "accepted_log");
audit.Property(row => row.Details).HasColumnType("jsonb"); // PostgreSQL consumer choice.
audit.Property(row => row.Id).HasColumnName("audit_id"); // Optional native customization.
```

EF's SQL Server and SQLite providers have no `JsonElement` mapping: map `Details` as text with a
value converter, as the [database support](../../../docs/compatibility.md#database-support)
section shows.

ConfigureAudit includes the relational
index ix_audit_subject_timeline on TenantKey, SubjectType, SubjectKey, OccurredAt and Id.
No additional setup call is required. Consumers can rename or replace the index through
native EF model configuration. Ownership, query filters and additional indexes remain
consumer choices.

The helper maps one provided AuditRecord type per context: ID primary key without generated
values, explicit snake_case columns, required/optional fields and the subject timeline
index. It selects no query filter, database-time default, ownership policy or retention behavior.
Configure those yourself when needed. TenantKey is an optional exact opaque string;
the technical envelope does not interpret null as access to all tenants. Under a PostgreSQL
row-level security policy on `tenant_key`, a null TenantKey can be neither inserted nor read
from a tenant context
([policy-only tables](../../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).

ConfigureAudit declares the `audit` save capability: register it with
`services.AddAuditValidation<TContext>()` and install the
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md) with
`ConfigureGloamingCapabilities<TContext>`, which runs the guard on every save. The guard validates tracked audit participation, not all business writes. Native EF bulk/raw
SQL bypasses it. Context construction, connection, migrations and final save/commit stay yours.

## Explicit usage

The caller chooses the successful business change, clock, ID and safe details before staging:

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
db.Add(changedBusinessRow);

var now = timeProvider.GetUtcNow();
audit.Stage(new AuditEntry(
    id: Guid.CreateVersion7(now),
    occurredAt: now,
    attribution: operationActor, // ActorContext already established by the consumer.
    source: "documents",
    action: "document.changed",
    subjectType: "document",
    subjectKey: documentKey,
    outcome: "accepted",
    schemaVersion: 2,
    details: JsonSerializer.SerializeToElement(new { Version = 4 }),
    reasonCode: "customer-request"));

await db.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Inside a transactional inbox handler, use the processor's existing transaction and stage only;
its processor owns save/completion/commit. Do not nest a new transaction.

AuditEntry requires a nonempty ID, attribution, nonblank source/action/subject type/
outcome, positive detail schema version and non-null/non-undefined JSON. Details hold at most
64 nested JSON containers, 1 MiB of canonical JSON, only values JSONB can store and no repeated
property name within an object: the
[`Gloaming.Json` admission rule](../../Gloaming.Json/README.md#admission-rule) shared with
messages and event appends. SubjectKey is the
optional item/aggregate ID; null permits a subject-wide or global event without inventing
an item ID. Supplied optional subject/tenant/reason strings cannot be
blank. Source, action, subject type, subject key, outcome, reason code and tenant key each have
at most 256 UTF-16 code units and no NUL character or unpaired surrogate, the
[`Gloaming.Json` text rule](../../Gloaming.Json/README.md#text-admission) shared with message
envelopes, so PostgreSQL can store them and the subject-timeline index entry stays within the
B-tree limit; actor and initiator keys are not checked by this rule. Accepted strings are preserved
exactly, with no parsing, trimming or case conversion. TenantKey is the final optional
constructor parameter, after ReasonCode. ReasonCode is an optional consumer-selected business
explanation, distinct from Outcome. For example, an accepted stock adjustment could use
action stock.adjusted with reason physical-count or damaged-stock. These codes explain why
the stock changed and can be displayed or filtered without interpreting Details. Consumers
own their vocabulary; both sample accepted-change wrappers currently omit a reason.
Details are cloned, independent of the original JsonDocument. OccurredAt is normalized to UTC and means caller observation time,
not commit time or a total order. PostgreSQL timestamp storage has microsecond precision.

ActorContext supplies executing Actor kind/key and optional initiator. Human/System kinds
remain distinct even with equal keys. Explicit Anonymous kind and absent initiator are
different. The library permits representable anonymous/tenantless attribution; consumer
policy decides whether it is acceptable. It never invents an initiator, reads HttpContext,
or treats message metadata as authority.

## Contextual consumer wrappers and timelines

Avoid constructing the full envelope in each business handler. A scoped consumer wrapper
can own its module source, accepted classification, schema and safe payload, and capture
actor/tenant, clock and generated ID:

```csharp
// Sales, after its accepted versioned update; owning transaction already active.
audit.ProfileChanged(customer.Id, address.Id, change.ExpectedVersion, customer.Version);

// Inventory, after an accepted inbox decision; processor owns save/commit.
audit.StockIssued(command.StockPositionId, accepted.Proposed.Version, command.Quantity);
```

These are the sample's internal
[SalesAudit](../../../samples/Wholesale/modules/Sales/Sales/SalesAudit.cs) and
[InventoryAudit](../../../samples/Wholesale/modules/Inventory/Inventory/InventoryAudit.cs),
not additional library APIs. They obtain trusted attribution and tenancy from the established
accessors; neither depends on Activity or incoming message metadata. The library introduces
no ambient context or automatic metadata fallback. Correlation, causation and trace IDs are
omitted from audit until a concrete business use earns them. Diagnostic telemetry remains
host-owned OTel setup; existing messaging metadata stays in inbox/outbox envelopes.

Both modules receive the subject timeline index from ConfigureAudit, without a
separate indexing call. Consumers can query a tenant-visible item timeline using native EF:

```csharp
var timeline = await db.Set<AuditRecord>()
    .Where(row => row.SubjectType == "customer" && row.SubjectKey == customerKey)
    .OrderBy(row => row.OccurredAt).ThenBy(row => row.Id)
    .ToArrayAsync(cancellationToken);
```

This assumes the consumer's tenant query filter and read authorization. Global entries are
queried separately with SubjectKey == null. Time/ID supplies deterministic display ordering,
not database commit order; no timeline endpoint, authorization or query service is added.

Keep provided EF rows as classes with reference identity. The pending-envelope guard
compares exact GetRawText values, including formatting. Structural JSON value equality is a
different comparison contract.

Source/action/outcome/reason/schema and detail disclosure have no library taxonomy.
Audit IDs are unique per table and Stage is not idempotent. Delivery/business semantic
deduplication remains a separate consumer responsibility.

## Payload schema versions

SchemaVersion describes the JSON Details contract for a consumer's source/action. It is not
the database migration version or the item's business version. Keep the payload type and its
version together inside the consumer wrapper:

```csharp
private sealed record StockIssuedDetailsV1(long Version, decimal Quantity)
{
    internal const int SchemaVersion = 1;
}

// The wrapper supplies both; its business caller supplies neither a schema nor JSON.
var schema = StockIssuedDetailsV1.SchemaVersion;
var details = JsonSerializer.SerializeToElement(new StockIssuedDetailsV1(version, quantity));
```

SalesAudit and InventoryAudit use this pattern. For an incompatible shape or changed meaning,
introduce V2 and its matching version. Preserve the V1 definition for readers of historical
entries. A renderer can dispatch by source/action/SchemaVersion using consumer-owned native
JSON deserialization. Additive compatibility is also a consumer decision. The library cannot
infer a semantic breaking change from property names, CLR type names or a JSON hash. No
audit codec, upcasting registry or automatic payload rewrite is added by this capability.

## Staging evidence and lifetime

AuditStageRegistry attaches one Registration to each AuditRecord instance through a
ConditionalWeakTable. Its key is the row object, not its GUID or the DbContext. The value
contains the ContextId (including pool lease), original immutable AuditEntry and exact native
transaction wrapper. The save guard requires that lease and the active transaction wrapper to
match and checks the tracked envelope; it checks a saved audit only while that wrapper is
current ([Errors and supported contract](#errors-and-supported-contract)). Staging and save
accept the current wrapper only while its
native transaction is active, by the shared `Pinned`
[transaction requirement](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors):
a native transaction committed, rolled back or disposed underneath EF's wrapper, or whose
connection closed, has ended. A copied/materialized/unstaged row has no evidence;
detach/reattach to another context or lease does not establish it.

The table does not keep the row alive. While a caller or tracker holds the row, the value
retains the transaction wrapper and may retain related managed objects. It neither opens
nor disposes a transaction; commit/rollback/disposal stay native caller obligations. Once
external row references are gone, the row/evidence graph can be garbage-collected. This is
not eviction at commit and not transaction reuse.

An `Unchanged` staged row costs one native key lookup per save in the original transaction.
`GetDatabaseValues` ignores EF query filters but honors database permissions and row-level
security. The writer must be able to read every mapped column of the staged rows to save again.
The guard first checks the tracked envelope against the staged one, then reads the row through
the shared stored reads of
[`Gloaming.EntityFrameworkCore`](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors)
and compares every mapped property with its tracked value, through the property's value comparer
unless a rule below applies. JSON compares structurally, ignoring the member order JSONB stores.
`DateTimeOffset` values compare by instant. Under Npgsql they also accept the tracked value cut to
whole microseconds from 2000-01-01 UTC, which is what Npgsql writes to PostgreSQL's timestamps.
Every other provider compares them exactly: SQL Server's `datetimeoffset` and EF's SQLite text
keep every tick, so a stored time that differs by even one tick rejects the next save. On a
column of lower precision, such as `datetimeoffset(3)`, a time the column cannot hold exactly
reads back changed and rejects the next save. Admitted details repeat no property name, so JSONB
keeps every member. Columns a
consumer maps onto `AuditRecord` beyond the envelope, such as shadow properties added through the
`ConfigureAudit` builder, are compared too: a value the database generates at insert reads back
as tracked, and any other value must round-trip within these rules. A value the database stores
differently from the tracked one, such as a `numeric` rounded to its scale, padded `char(n)` text
or a value a trigger rewrites, rejects every later save in the transaction. Custom mappings must
preserve the envelope within these comparison rules. Unstaged `Unchanged` query results cause no
lookup.

OutboxEnqueueRegistry uses the same row/context/transaction association. The event-sourcing
maintenance registry instead attaches evidence to a DbContext instance for its exact native
replacement. These are object-lifetime associations, unlike event contract registries keyed
by durable name/version, which must remain strongly held for decoding historical payloads.

## Errors and supported contract

Missing model configuration, missing/ended native transaction, changed transaction, unstaged
record insertion, staged-envelope changes, missing or mismatched stored rows, and tracked
audit updates/deletes fail with InvalidOperationException. A missing or mismatched stored row
fails with `An unchanged audit participant must already match stored values in the original
transaction.` Invalid envelope inputs use native
argument exceptions, including text the text rule rejects. Details beyond the admission limits
fail with `JsonException` at construction, before anything is staged.
EF/provider/concurrency failures propagate; no business fault classification is installed.

Multiple explicit saves are supported in the original transaction. The guard checks a saved audit
only while the EF transaction that staged it is current. Once that transaction is no longer current,
after EF commits, rolls back or disposes it, a later save in another transaction, or with none,
neither reads nor rejects the saved audit: the
[outbox guard](../../Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore/README.md) applies
the same rule to enqueued rows, so a context can run several operations in sequence. The guard
tells transactions apart by EF's transaction object: after `UseTransaction(null)` and a later
`UseTransaction` of the same native transaction, EF's new wrapper doesn't match, so a saved audit
counts as no longer current. While the staging wrapper is current, its native transaction must
stay active, as for staging; a native commit, rollback or disposal underneath it rejects the save.
A staged audit that no save reached stays bound to its transaction: a save after that
transaction is no longer current rejects with `Save audits in the active native transaction that
staged them.` until a fresh context replaces the one tracking it.
Cancellation/failure requires rollback/disposal and a fresh context for recovery. Native
commit-response loss can be ambiguous. The guard doesn't detect that a rollback removed a saved
audit: an unchanged already-saved tracked record is not evidence that it persisted or that a
rolled-back operation can safely reuse its context.

The PostgreSQL, SQL Server and SQLite proofs cover no implicit save, cross-connection
visibility, explicit commit, rollback, participant faults, cancellation, fresh recovery,
context/transaction association, duplicate IDs, guarded tracked writes, stored consumer-mapped
columns, details at the admission limits and text at the length bound in the subject-timeline
index. EF's SQLite provider cannot order the timeline by `OccurredAt` in a query. See the
[family contract](../docs/transactional-audit.md) and the
[database support table](../../../docs/compatibility.md#database-support).

The guard cannot detect a business change that omitted Stage, prove detail truth, prevent
privileged SQL, grant permission or make records tamper-evident. Consumer-specific commit
oracles prove the two selected workflows include their matching audit. Denial durability,
cross-module commits, retention jobs, exporters, query services and other providers are deferred.
