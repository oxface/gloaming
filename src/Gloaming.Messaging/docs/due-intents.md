# Finite durable due intents

`PostgresDueIntents<TContext>` retains a finite occurrence and its original outgoing envelope,
suppresses pending work, and stages bounded eligible handoff to the module's outbox.
It belongs to `Gloaming.Messaging.EntityFrameworkCore.Postgres` and enqueues through an
`IOutbox<TContext>`, such as a `PostgresOutbox<TContext>` from
[Gloaming.Messaging.Postgres](../Gloaming.Messaging.Postgres/README.md); no Hosting package is
required. The caller owns admission, source/business concurrency, native
ReadCommitted transaction, save, commit and repetition. No clock or publisher runs implicitly.

## Native setup

Map one provided occurrence table in the owning context. The outbox table is not in the EF
model: the module's migration creates it from the
[storage package's DDL](../Gloaming.Messaging.Postgres/README.md#tables) in the same database.

```csharp
// In the owning context's OnModelCreating:
model.ConfigurePostgresDueIntents("personnel", "due_intents");

// On the owning context, for the outbox registration and operations:
public static StorageTable Outbox { get; } = new("personnel", "outgoing");
```

Consumer migrations create both tables. `ConfigurePostgresDueIntents` enforces the package's
[quoted-identifier rule](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#identifiers)
for its schema and table names; the outbox's `StorageTable` follows the storage package's
[identifier rule](../Gloaming.Messaging.Postgres/README.md#identifiers).
Keep the [provided table](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#provided-tables).
Additional native indexes, grants and RLS policies are consumer-owned. EF query filters on
occurrences are unsupported. Release locks its bounded batch in native SQL, and EF would apply a
query filter only after that limit, so hidden occurrences could take every slot and hold their
locks. Restrict visible occurrences with consumer-deployed RLS policies instead; PostgreSQL
applies row security before the limit. Superusers and BYPASSRLS roles skip policies, and so
does the table owner unless the table forces row security. Constructing the operations validates
metadata, including this rule, without opening a database connection; save validation applies
the same checks.

Install the save coordinator in native scoped context options:

```csharp
services.AddPostgresOutbox<PersonnelDatabase>(PersonnelDatabase.Outbox);
services.AddPostgresDueIntents<PersonnelDatabase>();
services.AddDbContext<PersonnelDatabase>((provider, options) =>
    options.UseNpgsql(connection)
        .ConfigureGloamingCapabilities<PersonnelDatabase>(provider));
```

This registers due-intent validation, with native asynchronous reads in async saves, and the
scoped operations, which resolve the registered `IOutbox<PersonnelDatabase>`.
The save coordinator runs it on every native save overload. It never opens, commits or rolls
back a transaction. Raw/bulk SQL and deliberately omitted save wiring
remain outside the tracked-write contract.

## Occurrence, delivery and scope

Envelope payloads have unique object property names at every nesting level:
[envelope admission](../Gloaming.Messaging/README.md#payload-admission) rejects repeated names,
which JSONB would discard, so proposed and stored envelopes and repeated native saves agree.
This structural requirement does not interpret payload names, schemas or business meaning.

`DueIntentKey(scopeKey, scheduleId, occurrenceId)` identifies one retained occurrence. Scope is
an explicit nonblank ordinal key of at most 256 .NET characters; the two IDs are nonempty GUIDs.
The schedule identifies the consumer's source; a replacement uses a new occurrence. The outgoing
MessageId independently identifies delivery. Stage inserts a new occurrence; it does not infer
duplicate input equality or recover an earlier business result. Native uniqueness rejects reused
retained keys/delivery IDs during ordinary saving. A separately selected logical command receipt
can preserve the outcome of an uncertain reschedule; this package takes no receipt dependency.

Scope selects technical work. Optional envelope TenantKey is retained independently and can be
null for tenantless work. Neither grants authority, selects an Organization or establishes an
operation context. Consumers admit the requested scope and configure any database policy.

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(token);
// Lock/check the source and decide the new generation using consumer-owned business rules.
var intents = new PostgresDueIntents<PersonnelDatabase>(
    database, new PostgresOutbox<PersonnelDatabase>(PersonnelDatabase.Outbox));
await intents.SuppressAsync(previousKey, token);
intents.Stage(newKey, explicitlyCalculatedDueAt, originalOutgoingMessage);
await database.SaveChangesAsync(token);
await transaction.CommitAsync(token);
```

Stage performs no I/O and owns a copy of the complete envelope: delivery ID, route, name/schema,
JSON, optional tenant and diagnostic fields. JSONB retains JSON values, not lexical bytes.
Reader-before-writer payload compatibility remains consumer-owned. The releaser forwards opaque
payloads and cannot determine whether a receiver supports a schema or whether work remains useful.

Use a complete occurrence key once per operation context. Suppress rejects a matching tracked
occurrence, including an unsaved Stage. Release requires no tracked occurrences for its selected
scope. Every Suppress that finds its occurrence leaves it tracked, whatever result it returns,
whether or not release could rebuild its envelope and whatever the context's query tracking
default, so release a scope in a context that has not
suppressed in it. These rules prevent a fresh locked query from silently reusing stale tracked lifecycle
values. Business/source rows and different occurrence keys may compose in the same transaction.

## Eligibility, suppression and handoff

DueAt and release cutoff are caller-supplied UTC instants at PostgreSQL microsecond precision:
offset must be zero and ticks divisible by ten. Finer precision is rejected instead of silently
changing eligibility. A due instant survives deployment/configuration changes until an explicit
business replacement suppresses the old occurrence and stages another.

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(token);
var releasedIds = await intents.ReleaseAsync(admittedScope, explicitCutoff, maximum: 100, token);
await database.SaveChangesAsync(token);
await transaction.CommitAsync(token);
// Existing outbox dispatch executes independently after this commit.
```

Release stages at most `maximum` (1–100) Pending occurrences with DueAt <= cutoff, ordered
by due time and complete schedule/occurrence identity. It scans at most 100 candidates to
allow progress past invalid envelopes without opening an unbounded scan. `FOR UPDATE SKIP LOCKED`
permits competing releasers; it supplies neither FIFO/fairness nor proof of an empty backlog.
Native locks last through caller commit/rollback. There is no expiring lease or publication here.

An unreadable envelope stays Pending; the releaser skips it and emits a warning with its
schedule/occurrence IDs through the context's logger factory, without logging envelope values.
Release enqueues the payload without the whitespace PostgreSQL adds when it renders the stored
value, and an occurrence whose payload the outbox refuses as longer than its budget is skipped
and logged the same way ([size budget](../../Gloaming.Json/README.md#size-budget)).
If none of the selected candidates can be released, `InvalidDataException` identifies the first
invalid occurrence. Roll back and dispose the failed context, then suppress the occurrence by
complete key or repair it; for an occurrence the outbox refuses, raising the outbox's
`maximumPayloadBytes` also lets it release. If the scan limit is reached with no valid work,
suppression is necessary before that call can reach healthy work farther back. No automatic
cancellation occurs.

Suppress takes the same row lock and returns a proposal until the caller commits. It checks
identity and lifecycle, not envelope validity, so it also cancels an occurrence that release
cannot rebuild. The payload is mapped as jsonb text, which the provider never parses, so no
retained payload stops it from reading the row. After the
cancellation is saved, a later save in the same context reads the stored row and fails if a
savepoint rollback undid it. Commit is still required; roll back the caller's transaction if
the surrounding operation fails.

| Result | Meaning |
| --- | --- |
| Suppressed | Locked Pending is staged as Cancelled. |
| AlreadyCancelled | Retained cancellation already prevents release. |
| AlreadyReleased | Handoff has committed; this operation cannot recall it. |
| Missing | No visible occurrence matches the complete key. |

Release stages Pending to Released and inserts the exact retained envelope through the module's
outbox at once on the context's transaction, before the save. The outbox table must be in the
same database; the operations don't check that it exists, so a missing table fails at the first
release. Commit only after the save
succeeds: otherwise the messages commit while their occurrences stay pending.
Required validation observes the occurrence even when detached or prematurely accepted.
An Unchanged participant must already match native stored values in the original transaction;
the occurrence payload is compared as JSON, because PostgreSQL normalizes jsonb text on storage.
Native key reads detect premature AcceptAllChanges and rollback to a savepoint. Genuine repeated
saves, including SaveChanges(false) followed by AcceptAllChanges, remain supported. Values and
returned delivery IDs are proposals until native commit. The guard uses the shared
[staged-participation contract](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors).
Its stored reads select every mapped occurrence column, so a role that saves again in the same
transaction needs `SELECT` on those columns. The outbox insert needs INSERT on the outbox. A
pooled context starts each lease with fresh state.

The receiver still checks current source state, generation, due time and recipient/relevance
under its own concurrency protocol. Not-yet-due is distinct from stale work and may require
retrying the same delivery. Suppression cannot recall an accepted external effect or notification.
A receiver of a staged reminder might decide like this, in the delivery's transaction:

```csharp
var due = message.Payload.Deserialize<ReminderDue>(json)!; // the staged source and generation
var row = await LockCaseAsync(database, message.TenantKey!, due.CaseId, cancellationToken);
if (row is null || !row.IsActive || row.OccurrenceId != due.OccurrenceId)
    return Acceptance.Stale; // suppressed, replaced or finished since staging
if (row.DueAt > now)
    return Acceptance.NotDue; // retry the same delivery later
if (await NoticeExistsAsync(database, row.Id, row.OccurrenceId, cancellationToken))
    return Acceptance.Duplicate;
database.Add(new ReminderNotice(row.Id, row.OccurrenceId, row.Assignee));
return Acceptance.Accepted;
```

`LockCaseAsync` takes the consumer's own row lock, so a cancellation of the same case waits for
the receiver or the receiver sees the new generation. None of these types is a Gloaming API.

## Failure, deployment and lifetime

Operations require native PostgreSQL ReadCommitted with no ambient/enlisted transaction and
the original active native transaction/context lease. Invalid arguments use argument exceptions;
unsupported setup, tracked tampering, missing transaction and failed-operation reuse use
InvalidOperationException. Invalid retained values use InvalidDataException. Native SQL,
constraint/concurrency and cancellation failures propagate. Roll back and dispose failed state;
retry a fresh decision in a fresh context. No generic transaction/retry runtime is installed.

Rollback or process death before a release commits leaves its stored occurrence pending and
no committed handoff. Rolling back Stage leaves no new occurrence; rolled-back suppression
preserves the preceding stored state.
If commit acknowledgement is lost, dispose and inspect fresh state. A committed Released row
is not selected again. External delivery still has the outbox's ordinary at-least-once contract.

Keep Pending/Cancelled/Released evidence for the module lifetime. No pruning, expiry or ID-reuse
operation is supplied. Privileged removal ends its protection; Pending removal loses work.
Outbox retention remains a separate delivery-evidence decision after handoff.

Migration authority owns DDL and compatibility rollout. A module releaser needs schema USAGE,
SELECT/INSERT/UPDATE on occurrences and SELECT/INSERT on its outbox; it needs no occurrence
DELETE, outbox UPDATE, schema CREATE, superuser or bypass-RLS authority. These grants let a
module worker access all granted rows; scope parameters are not a database isolation mechanism.
Per-tenant operation requires consumer-deployed policies and admitted context. Native stored
verification reads must remain permitted. Do not run old writers against an incompatible schema
rename; pause/drain them for the consumer's forward migration.

## Executable consumers and limits

The test-owned [Personnel/Growth consumers](../tests/Fixtures/DueTimeIntent/README.md) stage,
suppress and release with different business generations and schemas; the receiver above is not
part of them. Provider tests retain actual lock races, cancelled waits, failed-save rollback and
opaque payload release.
The [contract tests](../tests/MessagingDueIntentsPostgres.IntegrationTests/DueIntentContractTests.cs) cover immutable
participation, repeated saves, savepoint rollback, native async reads, unsupported mappings
including query filters, and release under row security.
[Unreadable-row proofs](../tests/MessagingDueIntentsPostgres.IntegrationTests/DueIntentUnreadableTests.cs)
cover progress past invalid envelopes, cancellation by key and transaction rollback.
Before 1.0, a release may change this protocol without reading rows stored by an earlier
Gloaming version; the changelog's breaking changes then state the consumer's migration or drain.

The optional [recurrence package](../Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md)
adds calendar planning over this finite mechanism. Calendar/recipient policy, supplied scheduling
workers, workflow deadlines, automatic retention and external exactly-once effects are separate capabilities. This finite
mechanism does not make source/business predicates atomic across independent module commits.
