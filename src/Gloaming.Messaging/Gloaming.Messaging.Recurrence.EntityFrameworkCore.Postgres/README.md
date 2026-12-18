# PostgreSQL recurring intents

An optional bounded recurrence package over
[finite due intents](../docs/due-intents.md). It concentrates calendar evaluation, retained
generation/progress, stable occurrence identities and atomic finite-intent staging. It selects
Cronos 0.13.0 and the [PostgreSQL due-intent package](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md).
Finite scheduling remains independently usable.
There is no worker or implicit clock, transaction, schema migration, save or commit.

Import `Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres` for recurrence types,
`Gloaming.Messaging.EntityFrameworkCore.Postgres` for the finite mapping and
`Gloaming.Messaging.Postgres` for the module's outbox. The
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md) in `Gloaming.EntityFrameworkCore`
runs its save guards; native context/migration ownership remains visible.

## Composition

The owning native context maps two independent tables and selects required save guards. The
outbox operation does not require an EF mapping; the module's migration creates the outbox from
the [storage package's DDL](../Gloaming.Messaging.Postgres/README.md#tables).

```csharp
modelBuilder.ConfigurePostgresDueIntents("maintenance");
modelBuilder.ConfigurePostgresRecurrence("maintenance");

services.AddPostgresOutbox<MaintenanceDatabase>(new StorageTable("maintenance", "outbox"));
services.AddPostgresRecurrence<MaintenanceDatabase>();
// On this scoped context's options:
options.ConfigureGloamingCapabilities<MaintenanceDatabase>(serviceProvider);
```

The registration also adds the finite-intent guard, and the save coordinator runs them on both
native save paths. The registered operations resolve `IOutbox<TContext>`; a caller that
constructs `PostgresRecurringIntents<TContext>(database, outbox)` passes it directly.
Consumer-owned migrations deploy the fixed model and the outbox table before writers start;
never migrate automatically at runtime.

Each generation has the complete ordinal `(ScopeKey, ScheduleId, GenerationId)` key, exact text
definition/progress, positive bigint Revision concurrency token and integer State. Default table
is `recurring_intents`. Keep the
[provided table](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#provided-tables),
with no query filters on it or the occurrences. Schema and table names are quoted PostgreSQL
identifiers: each must be nonblank, contain no NUL character and have at most 63 UTF-8 bytes,
because PostgreSQL truncates a longer identifier. `ConfigurePostgresRecurrence` rejects any other
name with an `ArgumentException` for that parameter.
Scope is at most 256 .NET characters and independent of optional envelope tenancy.
The module worker needs schema USAGE and SELECT/INSERT/UPDATE on recurrence and finite tables,
plus SELECT/INSERT on outbox. Migration/retention authority remains separate; tenant RLS is not
implied.

Use a fresh context and its original explicit native ReadCommitted transaction for each decision.
Use each complete generation once in that context. Business rows and other complete generations
may participate. Register is a no-I/O proposal, then save and commit explicitly:

```csharp
var key = new RecurringIntentKey(scope, scheduleId, generationId);
var definition = RecurrenceDefinition.Every(
    "storage-rotation-v1", anchorUtc, TimeSpan.FromMinutes(5), MissedOccurrences.CatchUp(20));

await using var transaction = await database.Database.BeginTransactionAsync(token);
new PostgresRecurringIntents<MaintenanceDatabase>(database, outbox).Register(key, definition);
await database.SaveChangesAsync(token);
await transaction.CommitAsync(token);
```

A later fresh transaction invokes `PlanAsync(key, definition, observedAtUtc, maximumExamined,
envelopeFactory, token)`, then saves and commits its proposals. The factory receives MessageId,
OccurrenceId and nominal DueAt; construct an `OutgoingMessage` with that MessageId. The factory
must be pure: it must not perform I/O, send messages, mutate tracked rows or make another planning
call. Select payload/route/tenant/recipient policy explicitly. The resulting full envelope becomes
immutable finite work. A separate selected caller releases finite work into the outbox.

Register and planning are separate transactions: registration retains the generation but arms no
occurrence. Call Plan at the selected initial observation to arm its first occurrence. The anchor
is exclusive. Interval schedules measure elapsed UTC; a local calendar uses `RecurrenceDefinition.Cron`
with explicit five/six-field syntax, `TimeZoneInfo`, rules version and missed policy. `Every` adds
a fixed `TimeSpan`, so it cannot express calendar months, whose lengths differ: a monthly cadence
needs the cron form, for example `0 9 1 * *` with `RecurrenceCronFormat.FiveFields` for 09:00 on
the first of each month in the selected zone. No ambient local zone or wall clock is read. UTC
instants/intervals require microsecond precision. Cronos
forward semantics adjust spring gaps, run daily autumn times once and preserve interval occurrences
across both autumn offsets; see the pinned [Cronos DST contract](https://github.com/HangfireIO/Cronos/blob/v0.13.0/README.md#daylight-saving-time).
Business holidays, calendars, anchors, recipients and relevance remain consumer-owned.

## Bounded planning and clocks

Planning locks the generation row until commit. Competing planners subsequently observe committed
progress; different complete generations do not share that lock. Native lock waits honor cancellation.
Rows/identities/counts returned are proposals until commit. The native transaction atomically stores
progress and finite occurrences. Required guards reject omitted, detached, prematurely accepted,
modified or savepoint-reverted participants. Genuine successful saves and explicit native acceptance
are supported; a failed operation requires disposal and a fresh context/transaction.

- `Skip` omits unplanned occurrences at or before the explicit observation and arms one future
  occurrence. It does not recall previously armed work that later became overdue.
- `Coalesce` scans forward through a captured cutoff, retaining its scan position and candidate
  across commits. It emits only the final latest unplanned occurrence through that cutoff. Newer
  observations cannot move an in-progress cutoff. No partial candidate is emitted. A new window
  handles later backlog. No reverse cron lookup is used.
- `CatchUp(maximum)` emits the earliest unplanned occurrences, with an explicit bound of 1..100
  finite stages per call. The bound includes any newly armed future occurrence. Remaining work
  returns MoreWork; call again with a fresh context. A work budget may end a batch earlier.

`maximumExamined` is 1..4096 forward elapsed-candidate steps per call. Coalesce stages at most its
one elapsed candidate plus one future occurrence. Repeated early polls retain that single armed
future occurrence; they do not walk indefinitely into the future. MoreWork requests another bounded
decision; it makes no fairness or delay promise. Exact skipped counts are not supplied. When no
future occurrence exists the generation can remain Active with no additional work.

The highest observed instant is retained. An earlier observation plans at the retained instant and
leaves it in place, so planners whose clocks trail one another still progress. Already staged
nominal UTC instants and their delivery/occurrence identities never change. Identities use a
versioned SHA-256 derivation of the complete scope/schedule/generation/purpose/nominal instant;
unique native keys retain duplicate evidence. Do not reinterpret them as sortable IDs or regenerate
them after evidence removal.

## Calendar compatibility, cancellation and deployment

Definitions retain consumer version, anchor, expression/syntax or interval, missed policy/bound,
zone ID, caller-attested rule-data version and a hash of the zone's rules: its ID, base offset and
adjustment rules, without the display names, which the runtime localizes from the UI culture and
ICU data. A cron definition also retains the Cronos informational version, because Cronos computes
its occurrences. An interval definition is UTC tick arithmetic, so it retains no evaluator version.
No definition retains the .NET runtime version: a servicing patch, or a rolling deployment across
one, leaves interval generations planning, and cron generations too unless it changes the zone's
rules. Planning requires an exact match before progress changes. A changed zone, rules version or
Cronos version therefore refuses a cron generation, including a change in how the host represents
the same rules. There is no automatic "compatible" upgrade or silent recomputation of committed UTC
occurrences.

To change such an input, pin it first (the zone data source and the Gloaming or Cronos package
version), so the change is deliberate rather than picked up by a rebuild. Then stop each affected
generation (repeat `StopAsync` until MoreWork is false), switch the consumer's relevance row to a
new complete generation key and register it with the verified inputs, in the consumer's own
transactions. Choose the new anchor and missed policy so the new generation does not repeat
occurrences the old one already released. New generations derive new occurrence and delivery
identities; released finite work of the old generation is unaffected.

The zone-rules hash is a conservative mismatch check, **not** a portable complete semantic
fingerprint or a restorable frozen rules snapshot. The consumer verifies/pins the actual time-zone
data source loaded by its host and passes its immutable artifact identity as `rulesVersion`.
Include configured TZDIR or the platform's actual source in that attestation. The library does not
modify process-wide zone settings, load arbitrary rule files or infer a trusted tzdata version.
A move to another platform can load different rules under the same zone ID; attest it as a rules
change. The provider tests change each hashed part of a zone (base offset, rule dates, deltas and
both transitions) under the same zone ID and rules version and prove refusal before stored progress
or occurrences change; a change of display names alone still plans. They also prove that a stored
definition carries no runtime version, that an interval's carries no Cronos version, and that a
cron generation still refuses another Cronos version.

`StopAsync(key, maximum, token)` locks the generation, disables planning and suppresses at most
1..100 pending finite occurrences in the same transaction. Repeat fresh decisions until MoreWork
is false. Stopping prevents new planning even while suppression remains. A stopped generation
cannot restart. Stop does not require recreating its old calendar definition. Released finite work
is irrevocable; the receiver must check the consumer's current generation and business relevance.
Stopping and release races preserve the committed native outcome, never external recall.

The library retains separate generations; it does not choose one "current" business generation.
The consumer locks/updates its own relevance row and stops an old generation when replacing it.
Only register a replacement according to that policy. Registering another key alone does not stop
the old one. A retained complete key cannot be reused. Retain definitions, progress and finite
identity evidence for the module lifetime. Authorized explicit removal ends those protections and
requires a receiver/deployment plan; no automatic pruning is supplied.

Planning rebuilds the retained progress under the generation lock. Progress that direct SQL left
outside the planner's protocol makes `PlanAsync` throw `InvalidDataException`, with any decoder or
instant error as its inner exception, before progress or occurrences change. Unlike
unreadable inbox, outbox and due-intent envelopes
([ADR 0025](../../../docs/adr/0025-bounded-recurring-intents.md)),
nothing skips or recovers such a generation automatically. A retained definition that differs
from the one supplied fails planning with the `InvalidOperationException` above. `StopAsync` reads
neither definition nor progress, so it still stops the generation and suppresses its pending
occurrences; replace it as above. Repairing or removing such a row is consumer SQL.

On native save/commit, cancellation, callback or validation failure, dispose the entire operation.
The save guard uses the shared
[staged-participation contract](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors):
an `Unchanged` generation must match its stored values in the original transaction, and the read
selects every mapped column, so a role that saves again in the same transaction needs `SELECT` on
them. A pooled context starts each lease with fresh state.
A lost commit response may already mean success: inspect retained generation/progress/finite IDs
in fresh state. Do not replay an old proposal or blindly reuse its context. Business registration
uncertainty needs its own logical action receipt if the caller cannot recover its original key.
No exactly-once external effects follow from stable occurrence identity.

Deploy tables/grants and compatible readers first, then selected writers/planners. Existing finite
writers remain valid and do not acquire recurrence semantics. One provided format is supported.
Before 1.0, a release may change it without reading recurrence rows stored by an earlier Gloaming
version; the changelog's breaking changes then state the consumer's migration or
re-registration.
The [native fixtures](../tests/Fixtures/Recurrence/README.md) and provider tests exercise
different obligations.
