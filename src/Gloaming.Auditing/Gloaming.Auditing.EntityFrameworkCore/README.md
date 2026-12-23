# Gloaming.Auditing.EntityFrameworkCore

`IAudit<TDbContext>.Stage(AuditEntry)` tracks an explicitly selected audit entry in the same
typed EF context and active native transaction as its business change, so the entry commits or
rolls back with that change. It performs no I/O, save, commit, retry or publication;
`EfAudit<TDbContext>` implements it. A save guard rejects a save that edits or deletes a tracked
audit, or writes one outside the transaction that staged it.

Dependencies are `Gloaming.ActorIdentity`, `Gloaming.EntityFrameworkCore`, `Gloaming.Json` and EF
Core Relational. The library resolves no actor, clock, tenant, codec, provider, host or bus.
[ADR 0011](../../../docs/adr/0011-explicit-transactional-audit.md) records the decision.

## Setup

Register per owning context, in native scoped DI:

```csharp
services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connection));
services.AddScoped<IAudit<AppDbContext>, EfAudit<AppDbContext>>();
services.AddAuditValidation<AppDbContext>();
```

`AddAuditValidation` registers the save guard and installs the
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md), which runs the guard on every
save. Options you build by hand need `ConfigureGloamingCapabilities` too, and
[some mistakes report nothing](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks).
Map the record in the context's `OnModelCreating` with explicit schema and table names and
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
written with an exponent in full, up to 320 characters longer each. Admission doesn't decide which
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

The Wholesale sample has two such wrappers, internal to their modules and not library API:
[SalesAudit](../../../samples/Wholesale/modules/Sales/Sales/SalesAudit.cs) for accepted customer
profile changes and
[MembershipAudit](../../../samples/Wholesale/modules/Access/Access/MembershipAudit.cs) for
membership suspension and reactivation. Each reads the actor from the established actor accessor.
Sales reads the tenant from the established tenant accessor; Access takes it from the
membership's organization. Neither reads `Activity` or incoming message metadata, and neither sets
a reason code.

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

Both sample wrappers use this pattern. For an incompatible shape or changed meaning,
introduce V2 with its own version and keep the V1 definition for readers of historical entries. A
renderer can dispatch by source, action and schema version with consumer-owned JSON
deserialization. Whether an additive change keeps the version is the consumer's decision: the
library cannot infer a breaking change from property names, CLR type names or a JSON hash, and it
has no audit codec, upcasting registry or payload rewrite.

## Errors and supported contract

The guard runs on each synchronous or asynchronous save and throws before EF writes anything, for
two reasons:

- A tracked `AuditRecord` is modified or deleted, whether it was staged or queried.
- An unsaved audit's staging transaction is not the active one. A save that failed, or that ran with
  `acceptAllChangesOnSuccess: false`, leaves its audit unsaved in the context, so this covers a retry
  by an execution strategy on the same context and any later save after a rollback. The context can't
  save again while it tracks the audit: run each attempt, and whatever follows a failure, on a fresh
  context. A transaction that was committed, rolled back or disposed underneath EF, or whose
  connection closed, is not active. The guard learns this from the driver, without a command: a driver
  that keeps returning the connection and isolation level of an ended transaction passes the check, and
  its first command fails instead. Npgsql reuses its transaction object for the next transaction begun
  natively on the same connection, so an ended one then passes as the original; EF itself begins no
  transaction while its wrapper is current.

The guard reads tracked state only: it needs no grant and runs no query. A saved audit that is not
edited or deleted never blocks a later save, so a context can run several operations in sequence.

| Exception and message | Meaning |
| --- | --- |
| `InvalidOperationException`: `Configure this context's audit model before staging.` | `EfAudit` was created for a context whose model doesn't call `ConfigureAudit`. |
| `InvalidOperationException`: `Audit staging requires an active native EF transaction.` | `Stage` ran with no current EF transaction, or its native transaction had ended. |
| `InvalidOperationException`: `Register the 'audit' capability for <Context> with services.AddAuditValidation.` | The model calls `ConfigureAudit` but the context has no `AddAuditValidation` registration. The save coordinator throws it before any capability runs, where another capability's registration or an explicit call installed it. |
| `InvalidOperationException`: `Tracked audit records cannot be edited or deleted.` | A tracked audit is modified or deleted. |
| `InvalidOperationException`: `Save audits in the active native transaction that staged them.` | An unsaved audit is saved outside its staging transaction: in a retry or a later operation on the same context, without a transaction, through another context, or after the native transaction ended. |
| `ArgumentOutOfRangeException` from the `EfAudit` constructor | `maximumDetailsBytes` is not positive. |
| `ArgumentException` or a subclass | An `AuditEntry` value is missing, blank, out of range or JSON `null`, or text fails the text rule; the exception names the parameter. |
| `JsonException` | `details` fails [details admission](#details-admission), or `Stage` finds its JSON text longer than the budget: `The audit details value exceeds <n> bytes of JSON text.` |

EF, provider and concurrency failures propagate unchanged; no business fault classification is
installed.

## Limits

- The guard sees only tracked audits. It cannot detect a business change that omitted `Stage`,
  check raw or bulk SQL, prove that details are true, prevent privileged SQL, grant permissions or
  make records tamper-evident.
- The guard doesn't compare a staged audit with its entry: a change your code makes to it through EF
  before the save is stored.
- An audit your code adds to the context without `Stage`, such as a copy of a queried one, is stored
  without any of these checks unless its ID is already in the table.
- Rolling back to a savepoint undoes saved changes but leaves an audit that is not saved yet in the
  context. The next save in that transaction stores it, although the change it describes may be
  undone.
- The guard doesn't check that a saved audit is still stored: a tracked unchanged audit is not
  evidence that it persisted, or that a rolled-back operation can reuse its context. After a
  rollback, a rollback to a savepoint before the audit's save, or a premature `AcceptAllChanges`,
  later saves succeed without the audit. If an attempt fails after a successful save and is retried
  on the same context, EF takes the change as already saved, and the retry stores its new audit
  without the change.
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
on each database. The Wholesale integration tests check the audit of each sample change, and that a
change whose audit fails is rolled back:
[profile changes](../../../samples/Wholesale/IntegrationTests/Api/ProfileAuditTests.cs) and
[membership changes](../../../samples/Wholesale/IntegrationTests/Api/MembershipTests.Transactions.cs).
