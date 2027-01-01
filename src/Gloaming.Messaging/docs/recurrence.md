# Recurring intents

This guide is for a module that repeats work on a schedule. Recurrence keeps how far a calendar is planned
and stages each occurrence as a [due intent](due-intents.md), in one transaction. Nothing runs by itself:
your code polls, passes the current instant and owns the transaction, or registers the [hosted
worker](#plan-in-a-hosted-worker) that does.

It needs the storage package of [PostgreSQL](../Gloaming.Messaging.Postgres/README.md), [SQL
Server](../Gloaming.Messaging.SqlServer/README.md#recurrence) or
[SQLite](../Gloaming.Messaging.Sqlite/README.md). A cron calendar is in
[`Gloaming.Messaging.Cronos`](../Gloaming.Messaging.Cronos/README.md); the interval calendar needs no further
package.

## Setup

Create the generation table in a migration you own, from
`PostgresMessagingSchema.CreateRecurringIntentTableSql` or its SQL Server or SQLite counterpart, or from the
EF mapping. It belongs in the same database as the module's due-intent and outbox tables. Then construct the
store, or register it:

```csharp
var generationTable = new StorageTable("maintenance", "recurring_intents");

var recurrence = new PostgresRecurringIntents<Maintenance>(generationTable, dueIntents);

// Or, resolved as IRecurringIntents<Maintenance>:
services.AddPostgresDueIntents<Maintenance>(dueIntentTable, outboxTable);
services.AddPostgresRecurringIntents<Maintenance>(generationTable);
```

On SQL Server the names start with `SqlServer`, and on SQLite with `Sqlite`. `Maintenance` is the module's
[store key](../Gloaming.Messaging/README.md#role-contracts).

## Register, plan and release

The example uses a cron calendar. An `IntervalRecurrenceCalendar` or an `IRecurrenceCalendar` of your own
takes its place.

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
var envelopes = new RotationEnvelopes();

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
        transaction, key, calendar, missed, now, maxExamined: 100, envelopes, token);
    await transaction.CommitAsync(token);
    moreWork = plan.MoreWork;
} while (moreWork);

IReadOnlyList<Guid> released;
do
{
    await using var transaction = await connection.BeginTransactionAsync(token);
    released = await dueIntents.ReleaseAsync(transaction, key.ScopeKey, now, maxCount: 100, token);
    await transaction.CommitAsync(token);
} while (released.Count > 0);
// The outbox dispatcher publishes what was released.

sealed class RotationEnvelopes : IRecurrenceEnvelopeFactory
{
    public OutgoingMessage Create(RecurringOccurrence occurrence) =>
        new(
            occurrence.MessageId,
            "storage-worker",
            "maintenance.rotate",
            1,
            JsonSerializer.SerializeToElement(new { dueAt = occurrence.DueAt }));
}
```

`connection` is open, `clock` is a `TimeProvider` and `dueIntents` is the module's
`IDueIntents<Maintenance>`. Releasing is separate from planning and can run in another
worker, such as the [hosted one](due-intents.md#release-in-a-hosted-worker) in place of the second loop.

Registering stages nothing: the first planning call stages the first occurrence. Planning calls your
`IRecurrenceEnvelopeFactory` once for every occurrence that it stages. `Create` returns the message with the
message ID it is given, and must be pure: after a rollback, the same occurrence can be planned again. Null or
another ID throws `InvalidOperationException`. The complete message is stored when it is staged and doesn't
change afterwards, so leave to the receiver what can change until it is due. A payload longer than the due
intents' budget throws `JsonException`.

Every operation writes at once and never commits, so the progress and its occurrences last or vanish
together, also after a rollback to a savepoint. When an operation throws, roll the transaction back and
decide again on a new one.

### Plan in a hosted worker

The [hosting package](../Gloaming.Messaging.Hosting/README.md#plan-recurring-intents) has a worker that
repeats the planning, in place of the first loop. On EF Core, where the context is the store key:

```csharp
services.AddPostgresDueIntents<MaintenanceDbContext>(dueIntentTable, outboxTable);
services.AddPostgresRecurringIntents<MaintenanceDbContext>(generationTable);
services.AddEfInboxTransactionSource<MaintenanceDbContext>();

var polling = new WorkerPollingOptions { IdleDelay = TimeSpan.FromSeconds(5) };
services.AddRecurringGenerations<MaintenanceDbContext>([new(key, calendar, missed, envelopes)]);
services.AddRecurringIntentWorker<MaintenanceDbContext>(polling, maxExamined: 100);

// The worker that releases what the other one staged, in transactions of its own.
services.AddDueIntentScopes<MaintenanceDbContext>([key.ScopeKey]);
services.AddDueIntentWorker<MaintenanceDbContext>(polling, batchSize: 100);
```

It plans at the host's clock, one generation in each transaction, and comes back at once while a generation has
more work. It registers and stops none: `RegisterAsync` and `StopAsync` stay with your code. Several hosts can
run it side by side. A store without an EF context registers an `IInboxTransactionSource<TStore>` of its own, and
generations that change while the host runs come from an `IRecurringGenerationSource<TStore>` of your own.

## Calendars

A generation is one schedule with its calendar's description and its missed-occurrence policy. Planning with
any other description or policy throws `InvalidOperationException` before anything changes.

- `IntervalRecurrenceCalendar(version, anchor, interval)` counts elapsed time from the anchor.
- `CronRecurrenceCalendar` evaluates five or six cron fields in one time zone: `0 9 1 * *` is 09:00 on the
  first of each month. A daily time that a spring change skips is due at the first instant after the gap,
  and one that an autumn change repeats is due once. An interval expression such as `*/30 * * * *` is due in
  both repeated hours ([Cronos and daylight saving
  time](https://github.com/HangfireIO/Cronos#daylight-saving-time)).

The anchor itself is never an occurrence. Neither calendar reads the clock or the machine's local zone.
Holidays, recipients and whether the work is still relevant stay with your code.

A calendar that answers with an instant not after the one given, with an offset other than zero or with a
fraction of a microsecond makes registration and planning throw `InvalidOperationException` before anything
is stored: correct the calendar, or [replace the generation](#stop-and-replace).

On .NET 11, `TimeZoneInfo` is wrong for some hours in some zones around the new year after the last year
their zone file lists transitions for, 2038 with the usual full files
([dotnet/runtime#137673](https://github.com/dotnet/runtime/issues/137673)). A cron schedule that reaches
those hours can be refused that way, and the same generation then continues on a runtime that has the fix;
or it can skip, move or repeat an occurrence without a refusal.

A cron description holds the constructor's arguments, a hash of the zone's rules (its ID, base offset and
adjustment rules, without the localized names) and the Cronos version. A generation is therefore refused
after an update that changes the rules or Cronos, even when its instants would be the same. A .NET servicing
update alone doesn't refuse it. The hash only detects a difference: it names no tzdata release and restores
no rules. Pass the time-zone data your host really loads, `TZDIR` included, as `rulesVersion`, and treat a
move to another platform as a change of it.

To change any of this, pin the data and package versions first, then [replace the
generation](#stop-and-replace).

## Bounds and missed occurrences

| Policy | Occurrences that passed before they were staged |
| --- | --- |
| `Skip` | Are omitted. One already staged is kept, even if it is overdue. |
| `Coalesce` | Only the latest up to a cutoff is staged, after a scan has reached that cutoff. A scan can take several calls. Its cutoff stays fixed, and a later observation opens the next one. |
| `CatchUp(maxCount)` | Are staged from the earliest, at most `maxCount` per call, the next future one included. |

When none is left, one future occurrence is staged, with `CatchUp` only while the call is under its
`maxCount`. Calls before it is due stage nothing more. `maxExamined`, at least 1, bounds the passed
occurrences that one call steps through. `MoreWork` asks for another call and says nothing about when. A
calendar with no occurrence left stages nothing, and its generation stays active.

The latest observed instant is kept, and an earlier one plans at it, so planners whose clocks trail one
another still progress. Message and occurrence IDs are derived from the generation's key and the due
instant, so they stay the same however often an occurrence is planned. They are not sortable.

## Stop and replace

`StopAsync(transaction, key, maxCount, token)` ends planning and suppresses up to `maxCount` pending
occurrences. Repeat it until `MoreWork` is false. From the first call on, planning the generation stages
nothing, and it can't be started again. A released occurrence can't be recalled: its receiver checks whether
the work is still relevant.

To change a calendar, stop the generation, point your own business row at a new generation ID and register
that. Choose its anchor and policy so that it doesn't repeat occurrences the old one released: it derives
new IDs. Registering another generation doesn't stop the earlier one, and a stored key can't be used again:
the insert fails with the driver's unique violation.

Planning throws `InvalidDataException`, before anything changes, for progress that other SQL left
unreadable. Nothing skips or repairs such a generation. Stopping reads neither the calendar nor the
progress, so it still works.

## Transactions and storage

- Planning and stopping refuse some isolation levels; the
  [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#transactions-and-isolation),
  [SQL Server](../Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation) and
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#transactions) packages list them.
- Planning and stopping lock the generation until the transaction ends. A second caller waits, then decides
  on what the first committed. PostgreSQL and SQL Server lock no other generation; SQLite holds its one write
  lock.
- **Release in a transaction of its own.** On PostgreSQL and SQL Server, a transaction that releases an
  occurrence and then plans or stops its generation deadlocks with a `StopAsync` that waits for that
  occurrence. A release takes what is due in its whole scope, so it can hold occurrences of any generation
  there. The database ends one of the two transactions, and its caller gets the driver's exception: error
  40P01 on PostgreSQL, 1205 on SQL Server. Roll that transaction back and run all of it again in a new one.
- A key with no visible generation throws `InvalidOperationException`. SQL Server and SQLite first wait for an
  open registration of the key.
- After a lost commit response, plan again: it continues from whatever was committed and stages nothing
  twice. Stable IDs don't make external effects happen exactly once.
- On PostgreSQL and SQL Server the planner's login needs `SELECT`, `INSERT` and `UPDATE` on the generation and
  due-intent tables, and on PostgreSQL also `USAGE` on their schemas. Where PostgreSQL's row policies let it
  read pending occurrences but not update them, `StopAsync` suppresses none of those and `MoreWork` stays
  true, so the loop never ends.
- Keep generations for the module's lifetime; there is no retention for them. [Due-intent
  retention](due-intents.md#retention) can delete their closed occurrences, because planning only moves
  forward and stages none of them again.
- The update that moves a generation to `Stopped` records the database time in `stopped_at`.
  The store leaves it empty for `Active` and `Stopping`. Repeating the stop keeps the recorded time.

[ADR 0025](../../../docs/adr/0025-bounded-recurring-intents.md) records the decision.
