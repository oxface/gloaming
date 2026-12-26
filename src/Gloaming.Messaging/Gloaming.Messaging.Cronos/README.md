# Gloaming.Messaging.Cronos

A cron calendar for the recurring intents of Gloaming.Messaging: `CronRecurrenceCalendar` evaluates an
expression in one time zone with [Cronos](https://github.com/HangfireIO/Cronos).

## When to use it

Your schedule follows local time, or months, whose lengths differ. A schedule that repeats after a fixed
elapsed time needs only `IntervalRecurrenceCalendar` from `Gloaming.Messaging`, and not this package.

## Install

```bash
dotnet add package Gloaming.Messaging.Cronos
```

It brings `Gloaming.Messaging` and Cronos. It registers nothing, and brings no storage package, EF Core or
worker.

## Example

02:30 every night in Kyiv:

```csharp
using Gloaming.Messaging.Cronos;

var calendar = new CronRecurrenceCalendar(
    version: "nightly-rotation-v1",
    anchor: new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero),
    expression: "30 2 * * *",
    format: RecurrenceCronFormat.FiveFields,
    zone: TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv"),
    rulesVersion: "tzdata-2026b");
```

Pass it to `RegisterAsync` and `PlanAsync` of the module's recurring intents.

## Guides

- [Recurring intents](../docs/recurrence.md): setup, planning, missed occurrences and stopping.
- [Calendars](../docs/recurrence.md#calendars): daylight saving time, and a fault of .NET 11 time zones that
  can refuse, move or skip an occurrence after a zone's last listed year.

## Expressions

| `RecurrenceCronFormat` | Fields |
| --- | --- |
| `FiveFields` | Minute, hour, day, month, day of week. |
| `SixFields` | Second, minute, hour, day, month, day of week. |

The constructor throws `CronFormatException`, from Cronos, for an expression that doesn't parse, and
`ArgumentException` for an anchor that isn't UTC at whole microseconds or for a blank argument.

## An update can refuse a generation

A stored schedule, a generation, keeps the description of its calendar, and planning with any other
description throws `InvalidOperationException`. The description holds your arguments, a hash of the zone's
rules and the Cronos version, so after an update of the time-zone data or of Cronos that changes either, the
generation is refused, even when its instants would be the same. [Stop it and register a new
one](../docs/recurrence.md#stop-and-replace).
