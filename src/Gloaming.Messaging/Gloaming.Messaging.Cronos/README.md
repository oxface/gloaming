# Cron calendar for recurring intents

`CronRecurrenceCalendar` is an `IRecurrenceCalendar` for a cron expression in one time zone,
evaluated by [Cronos](https://github.com/HangfireIO/Cronos). Use it for local times and for months,
whose lengths differ. `RecurrenceCronFormat` says which fields the expression has:

| Format | Fields |
| --- | --- |
| `FiveFields` | Minute, hour, day, month, day of week. |
| `SixFields` | Second, minute, hour, day, month, day of week. |

Recurring intents themselves are in [Gloaming.Messaging](../Gloaming.Messaging/README.md) and the
storage packages and need no Cronos, so an interval schedule does not need this package. The
[recurrence guide](../docs/recurrence.md) has setup, planning, missed occurrences and stopping.

The package depends on Cronos and Gloaming.Messaging. It registers nothing and has no EF, database
driver or worker dependency.

## Use

```bash
dotnet add package Gloaming.Messaging.Cronos
```

```csharp
var calendar = new CronRecurrenceCalendar(
    version: "nightly-rotation-v1",
    anchor: new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero),
    expression: "30 2 * * *",
    format: RecurrenceCronFormat.FiveFields,
    zone: TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv"),
    rulesVersion: "tzdata-2026b");
```

Pass it to `RegisterAsync` and `PlanAsync` of the module's recurring intents. A generation keeps its
calendar's description, which includes a hash of the zone's rules and the Cronos version, so it is
refused after an update changes either.
[Calendars](../docs/recurrence.md#calendars) covers that, daylight saving time and a limit of .NET 11
time zones. The [calendar tests](../tests/Messaging.Tests/RecurrenceCalendarTests.cs) prove daylight
saving and changed rules.
