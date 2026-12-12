# 0042: Event payload admission

Date: 2026-12-09. Status: Implemented. The shared implementation moved to the `Gloaming.Json`
package under [0044](0044-json-admission-package.md). Amended 2026-12-12: payloads also reject
repeated property names (see the amendment below).

The committed feed captures each source row as JSONB, parses at most 65 nested containers and
returns at most 16 MiB of envelope text per page ([0028](0028-committed-feed-and-projection-generations.md),
[0034](0034-durable-json-depth.md)). `EventStore.AppendAsync` checked only that a payload was
non-null JSON. An appended event deeper than 64 containers, or rendering larger than the
projection's byte limit, therefore failed `ProjectNextAsync` at the same entry on every turn and
generation. Feed rows are append-only, so the library offered no recovery.

## Decision

`EventStore.AppendAsync` admits each event payload with the message rule from
[0040](0040-canonical-message-payload-budget.md): at most 64 nested containers and 1 MiB
(1,048,576 bytes) of canonical JSON, measured as the PostgreSQL JSONB text rendering. A violation
throws `JsonException` while the batch is encoded, before the stream header, any event row or
inline state is tracked. The limit is the same internal constant, not an option.

The required-inline-state save guard applies the same payload rule at save. It runs from
`ValidateEventStreamChanges` and from the registered `event-streams` capability, and it checks
every inserted row whose envelope type `ConfigureRequiredInlineState` registers, including rows
staged directly through EF and rows whose payload changed after `AppendAsync`. A JSON `null`
or undefined payload throws `InvalidOperationException`; an inadmissible payload throws
`JsonException`. Either way the save fails before EF sends its write commands. A change to an
already saved event row, including its payload, fails the guard's append-only check instead.
The guard keeps no record of what `AppendAsync` admitted, so it checks each appended payload a
second time.

Messages and events share one implementation, `JsonAdmission` in the
[`Gloaming.Json`](../../src/Gloaming.Json/README.md) package, which both packages reference
([0044](0044-json-admission-package.md)). This decision originally compiled an internal source
file into each package; 0044 replaced that.

An admitted payload is readable by the feed. Its envelope is the payload plus the row's other
columns, so a projection over an `EventStore` journal needs a page byte limit above 1 MiB. With
the supplied `StoredEventRecord` envelope, 2 MiB is sufficient. Consumer-added columns count
toward the envelope too, and consumers bound them.

## Consequences

This is a breaking admission change. Before 1.0 no retained-data compatibility or migration is
supplied. An inadmissible journal row can still be written by an EF save that bypasses the guard
(the context omits it, or no required inline state registers the row's envelope type, which raw
streams can use) after the row was staged directly or its payload replaced, and by other
sessions or direct SQL. The
committed feed keeps its own read-time limits because it also captures sources written by native
sessions, which this admission does not cover. History reads, rebuilds and regeneration do not
re-admit stored payloads. Workflow ledgers remain consumer-bounded; contribution values are
admitted under [0048](0048-envelope-payload-admission.md) and audit details under
[0045](0045-audit-details-admission.md). See the
[event store contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission)
and the [feed contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md#explicit-reads-and-turns).

## Amendment 2026-12-12: repeated property names

Under [0048](0048-envelope-payload-admission.md), `JsonAdmission` also rejects any object that
repeats a property name at any nesting level, compared ordinally after decoding escapes, because
JSONB keeps only the last one. The rule has no option, so `AppendAsync` and the
required-inline-state save guard apply it with the other limits: an event payload such as
`{"x":1,"\u0078":2}` throws `JsonException` while the batch is encoded, and an inserted row
staged directly or replaced after `AppendAsync` throws it before EF writes. Names that differ
only in case, or repeat only across separate objects, remain admitted. This is a further
breaking admission change; before 1.0 no retained-data migration is supplied, and stored rows
hold no repeated names because JSONB cannot retain them.
