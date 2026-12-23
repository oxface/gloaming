# Gloaming.Auditing.EntityFrameworkCore

`IAudit<TDbContext>.Stage(AuditEntry)` tracks an explicitly selected audit entry in the same
typed EF context and active native transaction as its business change, so the entry commits or
rolls back with that change. It performs no I/O, save, commit, retry or publication;
`EfAudit<TDbContext>` implements it. A save guard rejects a save whose tracked audits don't match
what was staged in that context and transaction.

Dependencies are `Gloaming.ActorIdentity`, `Gloaming.EntityFrameworkCore`, `Gloaming.Json` and EF
Core Relational. The library resolves no actor, clock, tenant, codec, provider, host or bus.
[ADR 0011](../../../docs/adr/0011-explicit-transactional-audit.md) records the decision.

## Setup

Register per owning context, in native scoped DI:

```csharp
services.AddScoped<IAudit<AppDbContext>, EfAudit<AppDbContext>>();
services.AddAuditValidation<AppDbContext>();
services.AddDbContext<AppDbContext>((provider, options) =>
    options.UseNpgsql(connection).ConfigureGloamingCapabilities<AppDbContext>(provider));
```

`AddAuditValidation` registers the save guard, and `ConfigureGloamingCapabilities` installs the
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md), which runs the guard on every
save. Map the record in the context's `OnModelCreating` with explicit schema and table names and
the provider's JSON mapping:

```csharp
var audit = modelBuilder.ConfigureAudit("operations", "accepted_log");
audit.Property(row => row.Details).HasColumnType("jsonb"); // PostgreSQL.
audit.Property(row => row.Id).HasColumnName("audit_id"); // Optional native customization.
```

`ConfigureAudit` maps one `AuditRecord` per context: an ID key without generated values,
snake_case columns, required and optional fields and the
[subject timeline index](#subject-timeline-index). It returns the editable native builder and
selects no query filter, database-time default, ownership policy or retention. EF's SQL Server and
SQLite providers have no `JsonElement` mapping: map `Details` as text with a value converter, as
[database support](../../../docs/compatibility.md#database-support) shows. Context construction,
connection, migrations, save and commit stay yours.

## Usage

The caller chooses the accepted business change, clock, ID and safe details, then stages the
entry in the transaction that owns the change:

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
    schemaVersion: 2,
    details: JsonSerializer.SerializeToElement(new { Version = 4 }),
    reasonCode: "customer-request"));

await db.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

You can save several times in that transaction; disposal never commits. After a failed save,
failed participant or cancellation, roll back and continue with a fresh context. Consumer code
owns retry and the reconciliation of an ambiguous commit response. Inside a transactional inbox
handler, stage only: the processing step's caller begins the transaction (for example with
`EfInboxTransactionSource<TContext>`), the `EfInboxHandler` base saves, and the caller commits
with completion. Don't use a context concurrently, rebind actor or tenant within an operation, or nest
or replace the transaction around staged entries.

## Audit envelope

`AuditEntry` checks its values when it is constructed, before anything is staged:

| Parameter | Rule |
| --- | --- |
| `id` | Nonempty. Unique per table; `Stage` is not idempotent, so deduplicating redelivered or repeated business operations stays the consumer's job. |
| `occurredAt` | Normalized to UTC. The caller's observation time, not commit time or a total order. PostgreSQL stores whole microseconds. |
| `attribution` | Required `ActorContext`: the executing actor and an optional initiator. |
| `source`, `action`, `subjectType` | Required and nonblank. |
| `subjectKey` | Optional item or aggregate ID, nonblank when supplied; `null` records a subject-wide or global event. |
| `schemaVersion` | Positive; see [payload schema versions](#payload-schema-versions). |
| `details` | Required JSON value, not `null` or undefined; see [details admission](#details-admission). |
| `outcome` | Optional, `"accepted"` unless set, and nonblank. Free text: set it when you also record rejected or failed actions. |
| `reasonCode`, `tenantKey` | Optional, the last two parameters; nonblank when supplied. |

Source, action, subject type, subject key, outcome, reason code and tenant key must also pass the
[`Gloaming.Json` text rule](../../Gloaming.Json/README.md#text-admission), which keeps a
[subject timeline index](#subject-timeline-index) entry within PostgreSQL's B-tree limit. Actor
and initiator keys come from `ActorId` values and are not checked by that rule. Accepted text is
kept exactly, with no parsing, trimming or case conversion.

The reason code is an optional business explanation, distinct from the outcome: an accepted
`stock.adjusted` action could use `physical-count` or `damaged-stock`, which can be displayed or
filtered without reading the details. The tenant key is an opaque exact string, and `null` does not
mean every tenant. Under a PostgreSQL row-level security policy on `tenant_key`, a null tenant key
can be neither inserted nor read from a tenant context
([policy-only tables](../../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).

Attribution keeps Human and System kinds distinct even with equal keys, and an explicit Anonymous
actor differs from an absent initiator. The library accepts any representable attribution,
including anonymous and tenantless entries; consumer policy decides what is acceptable. It never
invents an initiator, reads `HttpContext` or treats message metadata as authority. The envelope
has no correlation, causation or trace fields: diagnostic telemetry is host-owned and messaging
metadata stays in the inbox and outbox envelopes.

### Details admission

The constructor admits `details` with the
[`Gloaming.Json` admission rule](../../Gloaming.Json/README.md#admission-rule) that message
envelopes and event store appends also apply. A rejected value throws `JsonException` before the
entry exists, so nothing is staged and the owning transaction is unaffected. Unlike that rule,
audit also rejects JSON `null`. The entry keeps its own copy of the original JSON text, so the
caller's `JsonDocument` can be disposed.

`EfAudit` checks the details' size when it stages the entry: JSON text longer than its budget in
UTF-8 bytes, counted as given ([size budget](../../Gloaming.Json/README.md#size-budget)), throws
`JsonException` before anything is tracked. The budget is the `maximumDetailsBytes` constructor
argument, 1 MiB (1,048,576 bytes) unless set; register a factory to set it:

```csharp
services.AddScoped<IAudit<SalesDbContext>>(provider =>
    new EfAudit<SalesDbContext>(provider.GetRequiredService<SalesDbContext>(), 64 * 1024));
```

The budget bounds the text written, not what a later read materializes: on PostgreSQL, JSONB
renders a space after every `,` and `:`, up to about one and a half times the text, and numbers
written with an exponent in full, up to 32 characters longer each. Admission doesn't decide which
fields are safe to keep, so classify and minimize details.

## Subject timeline index

`ConfigureAudit` includes the index `ix_audit_subject_timeline` on `TenantKey`, `SubjectType`,
`SubjectKey`, `OccurredAt` and `Id`; no other setup call is needed. Rename or replace it, or add
indexes, through native EF model configuration. Query an item's timeline with native EF:

```csharp
var timeline = await db.Set<AuditRecord>()
    .Where(row => row.SubjectType == "customer" && row.SubjectKey == customerKey)
    .OrderBy(row => row.OccurredAt).ThenBy(row => row.Id)
    .ToArrayAsync(cancellationToken);
```

This relies on your tenant query filter and read authorization. Query global entries with
`SubjectKey == null`. Time and ID give a deterministic display order, not commit order. EF's
SQLite provider cannot translate the ordering by `OccurredAt`; order in memory there
([database support](../../../docs/compatibility.md#database-support)).

## Consumer wrappers

Instead of building the envelope in each business handler, a module can own a scoped wrapper that
fixes its source, classification, schema version and safe payload and supplies the actor, tenant,
clock and generated ID. Its callers pass only the accepted change:

```csharp
// Sales, after its accepted versioned update; the owning transaction is already active.
audit.ProfileChanged(customer.Id, address.Id, change.ExpectedVersion, customer.Version);
```

The Wholesale sample has three such wrappers, internal to their modules and not library API:
[SalesAudit](../../../samples/Wholesale/modules/Sales/Sales/SalesAudit.cs) for accepted customer
profile changes, [InventoryAudit](../../../samples/Wholesale/modules/Inventory/Inventory/InventoryAudit.cs)
for accepted inbox stock issues and
[MembershipAudit](../../../samples/Wholesale/modules/Access/Access/MembershipAudit.cs) for
membership suspension and reactivation. Each reads the actor from the established actor accessor.
Sales and Inventory read the tenant from the established tenant accessor; Access takes it from the
membership's organization. None reads `Activity` or incoming message metadata, and none sets a
reason code.

## Payload schema versions

`SchemaVersion` describes the JSON details contract for a consumer's source and action. It is not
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

All three sample wrappers use this pattern. For an incompatible shape or changed meaning,
introduce V2 with its own version and keep the V1 definition for readers of historical entries. A
renderer can dispatch by source, action and schema version with consumer-owned JSON
deserialization. Whether an additive change keeps the version is the consumer's decision: the
library cannot infer a breaking change from property names, CLR type names or a JSON hash, and it
has no audit codec, upcasting registry or payload rewrite.

## Errors and supported contract

The guard checks every tracked `AuditRecord` on each synchronous or asynchronous save and throws
before EF writes anything:

- A staged audit is bound to the context lease and the EF transaction object that were current at
  `Stage`. Every save of it, while EF still reports it as added, must run in that transaction, and
  the native transaction must still be active. A native transaction committed, rolled back or
  disposed underneath EF's wrapper, or whose connection closed, has ended
  ([transaction requirement](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors)).
- While the staging transaction stays current, each later save rereads every saved audit by key in
  that transaction and compares every mapped column with its tracked value. This tells a real save
  apart from a premature `AcceptAllChanges` or a save that a savepoint rollback undid. It costs one
  key lookup per saved audit per save. The read ignores query filters, but database grants and row
  security apply: the saving role needs `SELECT` on every mapped column and must see its own rows.
- Once EF no longer has the staging transaction current, because it committed, rolled back or
  disposed it, later saves neither read nor reject the audits it saved, so a context can run
  several operations in sequence. The guard tells transactions apart by EF's transaction object:
  after `UseTransaction(null)` and a later `UseTransaction` of the same native transaction, a saved
  audit counts as no longer current and an added one is rejected.

Stored values must read back as tracked. JSON compares structurally, ignoring the member order
JSONB stores. `DateTimeOffset` values, the envelope's and any you map, match when the stored value
is less than one microsecond from the tracked one, the same rule on every database: PostgreSQL
keeps whole microseconds, and SQL Server and SQLite keep every tick. On a
lower-precision column such as `datetimeoffset(3)`, a time a microsecond or more from what the
column holds therefore
reads back changed and, while the staging transaction is current, rejects the next save. Columns
you map onto
`AuditRecord` beyond the envelope, such as shadow properties added through the `ConfigureAudit`
builder, are compared too. A value the database generates at insert reads back as tracked; a value
it stores differently, such as a `numeric` rounded to its scale, padded `char(n)` text or a value a
trigger rewrites, rejects every later save in the transaction.

| Exception and message | Meaning |
| --- | --- |
| `InvalidOperationException`: `Configure this context's audit model before staging.` | `EfAudit` was created for a context whose model doesn't call `ConfigureAudit`. |
| `InvalidOperationException`: `Audit staging requires an active native EF transaction.` | `Stage` ran with no current EF transaction, or its native transaction had ended. |
| `InvalidOperationException`: `Register the 'audit' capability for <Context> with services.AddAuditValidation.` | The model calls `ConfigureAudit` but the context has no `AddAuditValidation` registration. The save coordinator throws it before any capability runs. |
| `InvalidOperationException`: `Tracked audit records cannot be edited or deleted.` | A tracked audit is modified or deleted. |
| `InvalidOperationException`: `Save audits in the active native transaction that staged them.` | An added audit that `Stage` didn't create in this context lease, such as a queried row added again; an added audit saved outside its staging transaction; or any save while the staging transaction is current but its native transaction has ended. |
| `InvalidOperationException`: `Do not change a staged audit envelope.` | A tracked audit differs from its staged entry: any change while added, including the exact details JSON text, or a difference under the comparison above once saved. |
| `InvalidOperationException`: `An unchanged audit participant must already match stored values in the original transaction.` | A saved audit's stored row is missing or differs: EF accepted it without saving it, a savepoint rollback undid it, or the database stores a value differently. |
| `ArgumentOutOfRangeException` from the `EfAudit` constructor | `maximumDetailsBytes` is not positive. |
| `ArgumentException` or a subclass | An `AuditEntry` value is missing, blank, out of range or JSON `null`, or text fails the text rule; the exception names the parameter. |
| `JsonException` | `details` fails [details admission](#details-admission), or `Stage` finds its JSON text longer than the budget: `The audit details value exceeds <n> bytes of JSON text.` |

EF, provider and concurrency failures propagate unchanged; no business fault classification is
installed.

## Limits

- The guard sees only tracked audits. It cannot detect a business change that omitted `Stage`,
  check raw or bulk SQL, prove that details are true, prevent privileged SQL, grant permissions or
  make records tamper-evident.
- An added audit that no save reached stays bound to its transaction. Once that transaction is no
  longer current, every save of the context is rejected while it tracks the audit; roll back and
  replace the context.
- Because saved audits are checked only while their staging transaction is current, an audit EF
  accepted without saving it (a premature `AcceptAllChanges`) is not caught once that transaction
  ends: a later business save in a new transaction on the same context commits without it.
- The guard doesn't detect that a rollback removed a saved audit: a tracked unchanged audit is not
  evidence that it persisted, or that a rolled-back operation can reuse its context.
- An entry commits or rolls back with its owning transaction, so an audit that must persist when
  the business change doesn't, such as a durable denial record, is not supported.
- One owning context and transaction: atomic audit across modules or over a shared connection is
  not supported.
- Initiators are not propagated from messages; the consumer supplies them.
- There is no retention job, query service, exporter or read authorization. Tracked deletes are
  rejected, so privileged retention needs an explicitly authorized native path.
- Reads neither admit nor validate stored rows, and rows written through native SQL or another
  writer were not admitted. Check enum and key consistency before using persisted rows as
  application state.
- PostgreSQL, SQL Server and SQLite are the proven providers; another provider needs its own proof.

Consumers decide which changes must be audited, which actors are permitted, the source, action,
outcome and reason vocabulary, sensitive fields and disclosure, details evolution, read access and
tenant visibility, indexes, database grants and retention.

## Tests

One [behavior suite](../tests/TestSupport) adopts the package in a plain tenantless EF context with
a custom table, ID column and consumer-mapped columns, and runs on each provider from the
repository root:

```bash
dotnet test --project src/Gloaming.Auditing/tests/AuditingPostgres.Tests/AuditingPostgres.Tests.csproj
dotnet test --project src/Gloaming.Auditing/tests/AuditingSqlite.Tests/AuditingSqlite.Tests.csproj
dotnet test --project src/Gloaming.Auditing/tests/AuditingSqlServer.IntegrationTests/AuditingSqlServer.IntegrationTests.csproj
```

The [database support table](../../../docs/compatibility.md#database-support) states what it proves
on each database. In the Wholesale integration tests, deferred constraint triggers prove that each
sample change commits with its audit:
[profile changes](../../../samples/Wholesale/IntegrationTests/Api/ProfileAuditTests.cs),
[membership changes](../../../samples/Wholesale/IntegrationTests/Api/MembershipTests.Transactions.cs)
and [stock issues](../../../samples/Wholesale/IntegrationTests/EventPersistence/InboxDispatchTests.cs).
