# 0042: Event payload admission

Date: 2026-12-09. Status: accepted; implemented for owner review.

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

Messages and events share one internal implementation, compiled into each package from
[`src/Shared/CanonicalJson.cs`](../../src/Shared/CanonicalJson.cs). Neither package gains a
dependency or public API.

An admitted payload is readable by the feed. Its envelope is the payload plus the row's other
columns, so a projection over an `EventStore` journal needs a page byte limit above 1 MiB. With
the supplied `StoredEventRecord` envelope, 2 MiB is sufficient. Consumer-added columns count
toward the envelope too, and consumers bound them.

## Consequences

This is a breaking admission change. Before 1.0 no retained-data compatibility or migration is
supplied; an inadmissible journal row can only exist through another writer or direct SQL. The
committed feed keeps its own read-time limits because it also captures sources written by native
sessions, which this admission does not cover. History reads, rebuilds and regeneration do not
re-admit stored payloads. Workflow ledgers, contribution values and audit JSON remain
consumer-bounded. See the
[event store contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission)
and the [feed contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md#explicit-reads-and-turns).
