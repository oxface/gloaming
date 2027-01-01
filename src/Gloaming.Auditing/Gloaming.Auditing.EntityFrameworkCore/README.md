# Gloaming.Auditing.EntityFrameworkCore

Stages an audit entry in your EF Core context, so that it is saved and committed together with the change that it
describes, or not at all.

## When to use it

- Some accepted changes need a lasting record of the actor, the action, the subject and a few details.
- The record must not exist without the change, nor the change without the record.

Your code decides what is audited; nothing is derived from the change tracker. An entry that must stay when the change
doesn't, such as a refused attempt, is [not supported](#not-supported).

## Install

```bash
dotnet add package Gloaming.Auditing.EntityFrameworkCore
```

It brings EF Core Relational, [`Gloaming.ActorIdentity`](../../Gloaming.ActorIdentity/Gloaming.ActorIdentity/README.md),
[`Gloaming.EntityFrameworkCore`](../../Gloaming.EntityFrameworkCore/README.md) and
[`Gloaming.Json`](../../Gloaming.Json/README.md), and no database provider.

## Example

```csharp
// In the context:
var audit = modelBuilder.ConfigureAudit("operations"); // The table is audit_entries.
audit.Property(row => row.Details).HasColumnType("jsonb"); // PostgreSQL

// In the registration:
services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connection));
services.AddAudit<AppDbContext>(); // IAudit<AppDbContext> and the save guard

// In the operation, with the injected AppDbContext and IAudit<AppDbContext>:
await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
db.Add(changedBusinessRow);

var now = timeProvider.GetUtcNow();
audit.Stage(new AuditEntry(
    id: Guid.CreateVersion7(now),
    occurredAt: now,
    attribution: actorContext, // The ActorContext of the operation.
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

## Guides

- [Setup](#setup), [registration](#registration), [staging and saving](#staging-and-saving) and
  [what the guard refuses](#what-the-guard-refuses).
- [What an entry holds](#what-an-entry-holds), with [details](#details-admission) and their
  [versions](#payload-schema-versions).
- [Your own wrapper](#your-own-wrapper), the [timeline of a subject](#timeline-of-a-subject) and
  [removing old entries](#removing-old-entries).
- [ADR 0011](../../../docs/adr/0011-explicit-transactional-audit.md): the reasons for the design.

## Setup

`ConfigureAudit` maps one `AuditRecord` table for each context, with column names in `snake_case`, the primary key
`pk_<table>` and the index for the [timeline](#timeline-of-a-subject). It returns EF's entity builder, so you can change
names and add indexes. It adds no query filter and no tenant ownership.

- **Keep the table's name short.** The mapping counts UTF-8 bytes in the timeline index name
  against EF's identifier limit, even on SQL Server. Table names can take 43 bytes on PostgreSQL,
  108 on SQL Server and 32,747 on SQLite.
- **Give `Details` a column type.** EF's SQL Server and SQLite providers have no mapping for `JsonElement`: map it as text
  with a value converter there, as [database support](../../../docs/compatibility.md#database-support) shows.
- **The table comes with your own migrations.** Give the application's login only `SELECT` and `INSERT` on it.

## Registration

Call `AddAudit<TContext>()` once for each context, after `AddDbContext`. It registers:

- **`IAudit<TContext>`,** scoped, as an `EfAudit<TContext>` on the context of the same scope.
- **The save guard,** with the [save coordinator](../../Gloaming.EntityFrameworkCore/README.md#registration) that runs
  it. For options that you build yourself, call `UseGloamingSaveCoordinator` too. Some mistakes
  [report nothing](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks), and then no guard runs.

`AddAudit<TContext>(maxDetailsBytes)` does the same with another [limit for the details](#details-admission).

**Repeated calls.** `AddAudit<TContext>()` keeps an `IAudit<TContext>` that is already registered, your own or one with
a limit, and a second call changes nothing. The overload with a limit throws `InvalidOperationException` when there is
one.

**By hand.** Where you construct `EfAudit` yourself or put a class of your own behind `IAudit<TContext>`, register that
and the guard:

```csharp
services.AddScoped<IAudit<AppDbContext>, EfAudit<AppDbContext>>(); // Or your own class.
services.AddAuditSaveGuard<AppDbContext>();
```

## Staging and saving

`Stage` adds the entry to the context's tracked changes. It sends no command, saves nothing and commits nothing.

- **It needs your open transaction,** the same one until the save. You can save several times in it, and one context can
  run several operations one after the other.
- **When a save or another part of the work fails, or is cancelled, roll back and go on with a new context.**
  The guard refuses to save an entry in another transaction while the context still holds it as added, so a retry on the
  same context can fail. It doesn't refuse one that EF took as saved: if that save was rolled back, the entry is silently
  missing. Run each attempt of an execution strategy on a context of its own.
- **`SaveChanges(acceptAllChangesOnSuccess: false)` leaves a written entry as added.** The guard then refuses a save in a
  later transaction on that context, even without new changes, until you accept the changes. Accept them
  only after the commit.
- **When a commit fails without telling you its outcome,** find out what was stored before you repeat the work.
- **In a transactional inbox handler, only stage.** The base class `EfInboxHandler` saves, and the caller of the
  processing step commits.
- **Staging twice stores two entries,** unless they have the same ID: the context refuses a second entry with an ID that
  it tracks, and the database one that is stored. When a message or a request is repeated, recognizing that is yours to
  do.

Don't use a context for two things at once. Keep the actor and the tenant the same for the whole operation, and don't
replace or nest the transaction while an entry is staged.

## What an entry holds

The constructor of `AuditEntry` checks the values, before anything is staged. A value that is missing, blank, out of range
or undefined, a text that fails the text rule, and JSON `null` as details throw `ArgumentException` or a class derived from
it, which names the parameter. Details that fail the [admission rule](#details-admission) throw `JsonException`:

| Parameter | Rule |
| --- | --- |
| `id` | Not empty, which the constructor checks. It must also be unique in the table: the context compares it with the entries that it tracks when you stage, and the database with the stored ones when you save. |
| `occurredAt` | When it happened by your clock, converted to UTC. It is not the commit time and gives no total order. PostgreSQL keeps whole microseconds. |
| `attribution` | An `ActorContext`: the actor who acted and, if any, the initiator. |
| `source`, `action`, `subjectType` | Your names for them. Required, not blank. |
| `subjectKey` | The key of one subject, or null when the action concerns none in particular. |
| `schemaVersion` | The [version of the details' shape](#payload-schema-versions), from 1. |
| `details` | A JSON value other than `null`; see [details admission](#details-admission). |
| `outcome` | `"accepted"` unless you set it. Free text, not blank. |
| `reasonCode` | Your code for the reason, or null. It can be shown or filtered without reading the details. |
| `tenantKey` | The tenant's key, or null for none. Null doesn't mean every tenant. |

A key or code that you give must not be blank. All texts except the actor's and the initiator's keys also follow the
[text rule](../../Gloaming.Json/README.md#text-admission) of `Gloaming.Json`, at most 256 UTF-16 code units, which keeps
an index entry within PostgreSQL's limit. Text is kept exactly.

- **The library doesn't judge the attribution.** It accepts an anonymous actor and an entry without a tenant, and invents
  no initiator. An anonymous initiator and no initiator are stored differently, and so are a person and a system with
  the same key. Initiators don't arrive with messages; you supply them.
- **There is no field for correlation or tracing.** Keep that in your telemetry.
- **Under a PostgreSQL row security policy on `tenant_key`,** an entry with a null key, or with another key than
  exactly the tenant's, can neither be inserted nor read in a tenant's context. The save refuses it, and a read
  doesn't return it
  ([policy-only tables](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).

### Details admission

The constructor refuses an undefined value and JSON `null` with `ArgumentException`, and then applies the
[admission rule](../../Gloaming.Json/README.md#admission-rule) of `Gloaming.Json`. A value that fails the rule throws
`JsonException`. The entry keeps its own copy of the text, so you can dispose the `JsonDocument`.

`Stage` checks the size, and throws `JsonException` for details over the
[size budget](../../Gloaming.Json/README.md#size-budget): 1 MiB unless you pass another limit to the
registration, or as `maxDetailsBytes` to the constructor of `EfAudit`:

```csharp
services.AddAudit<AppDbContext>(maxDetailsBytes: 64 * 1024);
```

PostgreSQL's `jsonb` [can return a longer text](../../Gloaming.Json/README.md#a-value-can-read-back-longer) than the budget
let in. Nothing checks whether a field is safe to keep, so store as little as you need.

### Payload schema versions

`schemaVersion` is the version of the JSON that one source and action writes, not of your database or of the changed item.
Keep it beside the type:

```csharp
private sealed record StockIssuedDetailsV1(long Version, decimal Quantity)
{
    internal const int SchemaVersion = 1;
}
```

For an incompatible shape or another meaning, add a V2 with its own version, and keep V1 for reading old entries. A
reader chooses the type by source, action and version. Whether an added field needs a new version is your decision; the
library detects no change of shape, and it converts and rewrites nothing.

## Your own wrapper

A module can put the source, the names, the version and the details behind one method, which also supplies the actor, the
tenant, the clock and the ID. Its business code then passes only the change:

```csharp
audit.ProfileChanged(customer.Id, address.Id, change.ExpectedVersion, customer.Version);
```

[SalesAudit](../../../samples/Wholesale/modules/Sales/Sales/SalesAudit.cs) and
[MembershipAudit](../../../samples/Wholesale/modules/Access/Access/MembershipAudit.cs) in the Wholesale sample are two
such wrappers.

## Timeline of a subject

`ConfigureAudit` adds the index `ix_<table>_subject_timeline` on tenant, subject type, subject key, time and ID, for a
query such as this:

```csharp
var timeline = await db.Set<AuditRecord>()
    .Where(row => row.SubjectType == "customer" && row.SubjectKey == customerKey)
    .OrderBy(row => row.OccurredAt).ThenBy(row => row.Id)
    .ToArrayAsync(cancellationToken);
```

- The example has no tenant filter. It can return matching entries from every tenant your login can see. For a single
  tenant, filter on `TenantKey` or use a tenant query filter or database policy that enforces that boundary. You decide
  who may read the entries.
- **The order is for display.** It is not the order of the commits.
- **On SQLite, EF can't translate the order by `OccurredAt`.** Order in memory there.

## What the guard refuses

On every save, synchronous or not, the guard throws before EF writes anything, for two reasons:

- A tracked audit record is modified or deleted, whether you staged it or read it.
- A staged entry isn't saved yet, and its transaction is no longer the open one of the context.

It reads only what the context tracks, so it needs no right in the database and runs no query. A saved entry that EF
accepted and nobody changes never blocks a later save. One that a save with `acceptAllChangesOnSuccess: false` wrote still
counts as not saved.

These throw `InvalidOperationException`:

| Message | Meaning |
| --- | --- |
| `Configure this context's audit model before staging.` | The model of the context that `EfAudit` got doesn't call `ConfigureAudit`. |
| `Audit staging requires the caller's open transaction.` | `Stage` ran without a transaction, or after it had ended. |
| `Register the 'audit' capability for <Context> with services.AddAuditSaveGuard.` | The model calls `ConfigureAudit`, and the guard isn't registered. `AddAudit` registers it too. Only an installed save coordinator reports it. |
| `Tracked audit records cannot be edited or deleted.` | A save would change or delete an entry. |
| `Save audits in the active native transaction that staged them.` | A save would store an entry outside the transaction that staged it: in a retry or a later operation on the same context, without a transaction, through another context, or after the transaction ended. |

`EfAudit` and `AddAudit` refuse a `maxDetailsBytes` that isn't positive with `ArgumentOutOfRangeException`.
Exceptions of EF and the database reach you unchanged.

## What the guard doesn't see

- **A change without `Stage`,** SQL and bulk writes. Privileged logins can change entries too: the records are not
  tamper-evident, and nothing proves that the details are true.
- **A change to a staged entry before it is saved.** It is stored as changed.
- **A record that your code adds to the context itself,** such as a copy of one that it read. It is stored without a check
  unless its ID is already in the table.
- **A rollback to a savepoint.** It undoes saved changes, but an entry that isn't saved yet stays in the context. The next
  save in that transaction stores it, although the change that it describes may be undone.
- **Whether a saved entry is still stored.** After a rollback, a rollback to a savepoint before the save, or an early
  `AcceptAllChanges`, later saves succeed without the entry. When an attempt fails after a save that succeeded and you
  repeat it on the same context, EF takes the change as saved, and the retry stores its new entry without the change.
  This is why each attempt needs a new context.
- **Some transactions that ended without EF.** The guard asks the driver whether the transaction is open, and sends no
  command. A driver that still answers for an ended transaction passes, and its first command fails instead. Npgsql
  uses one transaction object again for the next transaction that is begun without EF on the same connection, so an
  ended transaction can pass for the new one.
- **Rows on reading.** Rows that SQL or another program wrote were never checked. Check them before your application acts
  on them.

## Removing old entries

The package has no operation that deletes entries. Run SQL of your own, under a login that isn't the application's. Each
statement deletes at most 1000 entries from before the cutoff, the oldest first. The names are those of
`ConfigureAudit("operations")`.

PostgreSQL:

```sql
DELETE FROM operations.audit_entries
WHERE id IN (
    SELECT id FROM operations.audit_entries
    WHERE occurred_at < @before ORDER BY occurred_at LIMIT 1000);
```

SQL Server:

```sql
DELETE FROM operations.audit_entries
WHERE id IN (
    SELECT TOP (1000) id FROM operations.audit_entries
    WHERE occurred_at < @before ORDER BY occurred_at);
```

SQLite, where EF ignores the schema:

```sql
DELETE FROM audit_entries
WHERE id IN (
    SELECT id FROM audit_entries
    WHERE occurred_at < @before ORDER BY occurred_at LIMIT 1000);
```

- **Repeat the statement** until it deletes fewer than 1000 rows, and commit each time. Run one such job at a time.
- **The login needs `SELECT` and `DELETE` on this table,** and on PostgreSQL `USAGE` on the schema. Under PostgreSQL row
  security it also needs policies for `SELECT` and for `DELETE` that admit the same rows, those without a tenant included.
  An entry that the login can read but not delete can fill a batch on every run.
- **The statement covers every tenant** that the login can see. For one tenant, add a condition on `tenant_key` to the
  inner query.
- **No index of `ConfigureAudit` starts with the time,** because the one for the timeline starts with the tenant. So each
  statement reads the whole table. Add an index for a large table in your model, and create a migration:
  `audit.HasIndex(row => row.OccurredAt)`, on the builder that `ConfigureAudit` returns.
- **The statements are for the time as `ConfigureAudit` maps it.** If you map it with a conversion or a column type of
  your own, pass the cutoff in the stored form, which must sort by time, and run the inner `SELECT` first to see what it
  takes. On SQLite, a cutoff passed as text comes after every time that is stored as a number, so all entries match.
- **SQLite has no logins, and its times are text.** Pass the cutoff as a `DateTimeOffset` parameter in UTC, with
  `ToUniversalTime()`. In another offset, the text comparison takes the wrong entries.

## Not supported

- An entry that stays when its change is rolled back, and one entry for changes in several contexts or modules.
- An operation that deletes old entries, exporting them, and rights to read them. The guard refuses a delete through the
  change tracker; [SQL under a login of its own](#removing-old-entries) removes them.
- Databases other than PostgreSQL, SQL Server and SQLite are untested.
