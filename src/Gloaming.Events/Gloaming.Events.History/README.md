# Gloaming.Events.History

Checks that a range of stored events is complete and in order, before you decode it.

## When to use it

You read events from your own store or query and must not rebuild state from a history with a gap. The
[history reader](../../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#bounded-event-history)
of the EF event store already calls this package.

## Install

```bash
dotnet add package Gloaming.Events.History
```

It brings no other package.

## Example

```csharp
// rows: the selected events, ordered by version and read into memory.
EventHistory.ValidateRange(
    rows.Select(row => new HistoryPosition(row.StreamVersion, row.RecordedAt)),
    afterVersion: 0,
    throughVersion: header.Version);

var events = rows.Select(row => codec.Deserialize(row.EventName, row.SchemaVersion, row.Payload));
```

## Guides

- [What it checks](#what-it-checks) and [when it fails](#when-it-fails).
- [Gloaming.Events.Serialization](../Gloaming.Events.Serialization/README.md) decodes the events afterwards.

## What it checks

- **Versions.** The rows must be exactly the versions after `afterVersion` up to and including `throughVersion`, in
  order. A history from the start has `afterVersion` 0. Equal bounds need an empty range.
- **Recorded times.** They must not go back from one row to the next. Equal times are allowed. Two times are compared
  as instants, whatever their offsets.

It enumerates the rows once and keeps none of them.

**It says nothing about what you didn't pass:** events outside the range, the stream's header or owner, whether the
first time fits the event before it, or whether the range was still current. Select by version: to read up to a point
in time, find the last version recorded by then and read every version up to it, because a filter on the time alone
can leave out versions in between.

## When it fails

`EventHistoryException` has a message without any payload, and:

| `Reason` | `ExpectedVersion` | `ObservedVersion` |
| --- | --- | --- |
| `UnexpectedVersion` = 1: a gap, a duplicate or a wrong order | The version that should come next | The version of the row |
| `RangeMismatch` = 2: the range ends early or has too many rows | `throughVersion` | The last valid version, or the version of the first row too many. Without any row it is `afterVersion` |
| `RecordedTimeRegression` = 3: a time goes back | null | The version of the row |

A null sequence throws `ArgumentNullException`. A negative `afterVersion`, or a `throughVersion` before it, throws
`ArgumentOutOfRangeException`.

## Not supported

- Selecting, loading or decoding events, and snapshots.
- Appending, saving and retrying.
- Progress across streams: that is the
  [committed feed](../../Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#committed-event-feed-contract).
