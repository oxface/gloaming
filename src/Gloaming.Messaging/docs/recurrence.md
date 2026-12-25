# Recurring intents

Recurrence plans repeated work: it keeps how far a calendar is planned and stages each occurrence as
a [due intent](due-intents.md), in one transaction. It has three parts:

- the operations, the interval calendar and the missed-occurrence policies are in
  [`Gloaming.Messaging`](../Gloaming.Messaging/README.md);
- the stored generations are in the storage packages:
  [`Gloaming.Messaging.Postgres`](../Gloaming.Messaging.Postgres/README.md) has
  `PostgresRecurringIntents<TStore>` and
  [`Gloaming.Messaging.Sqlite`](../Gloaming.Messaging.Sqlite/README.md#recurrence)
  `SqliteRecurringIntents<TStore>`;
- a cron calendar, `CronRecurrenceCalendar`, is in
  [`Gloaming.Messaging.Cronos`](../Gloaming.Messaging.Cronos/README.md). Only that package needs
  [Cronos](https://github.com/HangfireIO/Cronos): recurring intents and the interval calendar don't.

```bash
dotnet add package Gloaming.Messaging.Postgres
dotnet add package Gloaming.Messaging.Cronos # only for a cron calendar
```

There is no worker, clock, migration or commit in any of them: the caller polls, supplies the
current instant and owns the transaction.

## Setup

Create the generation table from `PostgresMessagingSchema.CreateRecurringIntentTableSql`, copied into
a migration you own, or from the [EF mapping](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md),
in the same database as the module's due-intent and outbox tables. Then construct the store, or
register it:

```csharp
var generationTable = new StorageTable("maintenance", "recurring_intents");

var recurrence = new PostgresRecurringIntents<Maintenance>(generationTable, dueIntents);

// Or, resolved as PostgresRecurringIntents<Maintenance>:
services.AddPostgresDueIntents<Maintenance>(dueIntentTable, outboxTable);
services.AddPostgresRecurrence<Maintenance>(generationTable);
```

On SQLite the same names start with `Sqlite`
([SQLite recurrence](../Gloaming.Messaging.Sqlite/README.md#recurrence)).

`Maintenance` is the module's store key, by convention its context type when it uses EF. A second
registration for the same key throws `InvalidOperationException`. An EF caller passes
`GetDbTransaction()` of its context's transaction to every operation.

## Register, plan and release

The example uses the cron calendar of
[`Gloaming.Messaging.Cronos`](../Gloaming.Messaging.Cronos/README.md). Without that package, pass an
`IntervalRecurrenceCalendar` or your own `IRecurrenceCalendar`.

```csharp
var key = new RecurringIntentKey("maintenance", scheduleId, generationId);
var calendar = new CronRecurrenceCalendar(
    version: "nightly-rotation-v1",
    anchor: new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero),
    expression: "30 2 * * *",
    format: RecurrenceCronFormat.FiveFields,
    zone: TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv"),
    rulesVersion: "tzdata-2026b");
var missed = MissedOccurrences.Coalesce;

// Once, with the business change that starts the schedule.
await using (var transaction = await connection.BeginTransactionAsync(token))
{
    await recurrence.RegisterAsync(transaction, key, calendar, missed, token);
    await transaction.CommitAsync(token);
}

// On every poll. Instants are whole microseconds; the clock is finer.
var now = clock.GetUtcNow();
now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));

bool moreWork;
do
{
    await using var transaction = await connection.BeginTransactionAsync(token);
    var plan = await recurrence.PlanAsync(
        transaction, key, calendar, missed, now, maximumExamined: 100, Envelope, token);
    await transaction.CommitAsync(token);
    moreWork = plan.MoreWork;
} while (moreWork);

IReadOnlyList<Guid> released;
do
{
    await using var transaction = await connection.BeginTransactionAsync(token);
    released = await dueIntents.ReleaseAsync(transaction, key.ScopeKey, now, maximum: 100, token);
    await transaction.CommitAsync(token);
} while (released.Count > 0);
// The outbox dispatcher publishes what was released.

static OutgoingMessage Envelope(RecurringOccurrence occurrence) =>
    new(
        occurrence.MessageId,
        "storage-worker",
        "maintenance.rotate",
        1,
        JsonSerializer.SerializeToElement(new { dueAt = occurrence.DueAt }));
```

`connection` is open, `clock` is a `TimeProvider` and `dueIntents` is the module's
`IDueIntents<Maintenance>`. Releasing is separate from planning and can run in another worker.

Registering stages nothing: the first planning call stages the first occurrence. The envelope factory
must be pure and use the supplied `MessageId`. The complete envelope is stored when it is staged and
does not change afterwards.

Every operation writes at once and never commits, so the progress and its occurrences last or vanish
together, also after a rollback to a savepoint. When an operation throws, roll the transaction back
and retry the whole decision on a new one.

## Calendars

A generation keeps its calendar's description and its missed-occurrence policy. Planning with any
other description or policy throws `InvalidOperationException` before anything changes.

- `IntervalRecurrenceCalendar(version, anchor, interval)` counts elapsed time from the anchor.
- `CronRecurrenceCalendar`, from `Gloaming.Messaging.Cronos`, evaluates five or six cron fields in
  one time zone. Use it for local times and for months, whose lengths differ: `0 9 1 * *` is 09:00 on
  the first of each month. A daily time that a spring change skips is due at the first instant after
  the gap, and one that an autumn change repeats is due once. An interval expression such as
  `*/30 * * * *` is due in both repeated hours
  ([Cronos and daylight saving time](https://github.com/HangfireIO/Cronos#daylight-saving-time)).

The anchor itself is never an occurrence. No calendar reads the clock or the machine's local zone.
Holidays, recipients and whether the work is still relevant stay with the consumer. A calendar that
answers with an instant not after the one given, with an offset other than zero or with a fraction of
a microsecond makes registration and planning throw `InvalidOperationException` before anything is
stored: correct the calendar, or [replace the generation](#stop-and-replace). On .NET 11,
`TimeZoneInfo` is wrong for some hours in some zones around the new year after the last year their
zone file lists transitions for, 2038 with the usual full files
([dotnet/runtime#137673](https://github.com/dotnet/runtime/issues/137673)). A cron schedule that
reaches those hours can be refused that way, and the same generation then continues on a runtime that
has the fix; or it can skip, move or repeat an occurrence without a refusal.

A cron description holds the constructor's arguments, a hash of the zone's rules (its ID, base offset
and adjustment rules, without the localized names) and the Cronos version. A generation is therefore
refused after an update that changes the rules or Cronos, even when its instants would be the same.
A .NET servicing update alone does not refuse it. The hash only detects a difference: it identifies no
tzdata release and restores no rules. Pass the time-zone data your host really loads, `TZDIR`
included, as `rulesVersion`, and treat a move to another platform as a change of it.

To change any of this, pin the data and package versions first, then
[replace the generation](#stop-and-replace).

## Bounds and missed occurrences

| Policy | Occurrences that passed before they were staged |
| --- | --- |
| `Skip` | Are omitted. One already staged is kept, even if it is overdue. |
| `Coalesce` | Only the latest up to a cutoff is staged, after a scan has reached that cutoff. A scan can take several calls. Its cutoff stays fixed, and a later observation opens the next one. |
| `CatchUp(maximum)` | Are staged from the earliest, at most `maximum` per call, the next future one included. |

When none is left, one future occurrence is staged, and calls before it is due stage nothing more.
`maximumExamined` bounds the passed occurrences one call steps through. `MoreWork` asks for another
call; it promises neither fairness nor a delay. A calendar with no occurrence left stages nothing, and
its generation stays active.

The latest observed instant is kept, and an earlier one plans at it, so planners whose clocks trail
one another still progress. Message and occurrence IDs are derived from the generation's key and the
due instant, so they stay the same however often an occurrence is planned. They are not sortable.

## Stop and replace

`StopAsync(transaction, key, maximum, token)` ends planning and suppresses up to `maximum` pending
occurrences. Repeat it until `MoreWork` is false. A stopped generation cannot be started again, and a
released occurrence cannot be recalled: its receiver checks whether the work is still relevant.

To change a calendar, stop the generation, point your own business row at a new generation ID and
register that. Choose its anchor and policy so that it does not repeat occurrences the old one
released; it derives new IDs. Registering another generation does not stop the earlier one, and a
stored key cannot be used again.

Planning throws `InvalidDataException`, before anything changes, for progress that other SQL left
unreadable. Nothing skips or repairs such a generation. Stopping reads neither the calendar nor the
progress, so it still works.

## Transactions and storage

- Registration accepts any isolation level. On PostgreSQL planning and stopping require ReadCommitted
  and throw `InvalidOperationException` otherwise. Every operation refuses an ambient
  `System.Transactions` transaction. All of this happens before any SQL.
- Planning and stopping lock the generation until the transaction ends. A second caller waits, then
  decides on what the first committed. PostgreSQL locks no other generation; SQLite holds its one
  write lock.
- After a lost commit response, plan again: it continues from whatever was committed and stages
  nothing twice. Stable IDs do not make external effects happen exactly once.
- On PostgreSQL the planner's login needs schema `USAGE`, and `SELECT`, `INSERT` and `UPDATE` on the generation and
  due-intent tables. Where row policies let it read pending occurrences but not update them,
  `StopAsync` suppresses none of those and `MoreWork` stays true.
- Keep generations for the module's lifetime; no retention is supplied. [Due-intent
  retention](due-intents.md#retention) can delete their closed occurrences, because planning
  only moves forward and stages none of them again.
- Before 1.0 a release may change the stored form without reading generations stored by an earlier
  version; you decide whether to migrate, drain or discard them.

The decision is recorded in [ADR 0025](../../../docs/adr/0025-bounded-recurring-intents.md). The
[planner tests](../tests/Messaging.Tests/RecurrencePlannerTests.cs) prove the policies and bounds, the
[calendar tests](../tests/Messaging.Tests/RecurrenceCalendarTests.cs) daylight saving and changed
rules, and the [shared behaviour suite](../tests/Behaviour/Storage/RecurrenceBehaviour.cs) the
transactions, on PostgreSQL and SQLite. PostgreSQL's
[own tests](../tests/MessagingPostgres.Tests/RecurrenceTransactionTests.cs) add
competing planners.
