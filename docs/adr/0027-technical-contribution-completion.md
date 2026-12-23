# 0027: Technical contribution completion

Date: 2026-10-24. Status: Implemented.

## Context

Independent replies need retained named content, duplicate comparison and one terminal technical
outcome across concurrent arrivals and timeout. Consumers own participant and quorum choices,
authorization, business approval and relevance. These mechanics are the same for every consumer, so
the library owns them. The single-pending-request continuation runner
([0014](0014-bounded-durable-continuations.md)) remains independently usable.

## Decision

The contract, `IContributionSets<TStore>`, and the `ContributionSets<TStore>` base with the shared
sequence live in `Gloaming.Messaging`. A database package derives the sealed store that issues the
SQL ([0050](0050-messaging-storage-seam.md)): `PostgresContributionSets<TStore>` in
`Gloaming.Messaging.Postgres` and `SqliteContributionSets<TStore>` in `Gloaming.Messaging.Sqlite`.
Neither needs EF. SQL Server follows after 0.4.0 ([0050](0050-messaging-storage-seam.md#scope)). An
immutable complete work generation retains explicit expected contributor identities, a
consumer-selected required distinct count and original completion and optional timeout envelopes.
The database's own locks, a row lock on PostgreSQL and the write lock on SQLite, serialize
cooperating arrivals and timeout. The selected count enqueues one completion notice; an eligible
explicit timeout may win first. A technical count is not a weighted, permission or approval policy
engine.

Every operation writes at once on the caller's transaction and never commits, so progress, content
and the one terminal notice commit together; there is no save guard. The set reaches its notices
through the module's `IOutbox<TStore>` and its timeout signal through `IDueIntents<TStore>`
([0024](0024-finite-due-intent-handoff.md)), on the same transaction. The notice goes first, so an
outbox that refuses its size leaves nothing written. A signal whose row is gone leaves nothing to
suppress, so the set still closes. Receivers check the relevance of an already released signal. No
worker, clock or generic workflow graph is added. On PostgreSQL adding and timing out need
ReadCommitted; registration only inserts and accepts any isolation level.

The roster and original terminal envelopes are stored as versioned JSON (JSONB on PostgreSQL), and
registration admits them before it writes. Contributions retain an opaque name, version and JSON
payload. Producer payloads and templates pass [durable JSON
admission](0034-durable-json-admission.md) before they are accepted, so JSONB's collapse of repeated
property names cannot make an exact retry conflict or invalidate genuine stored evidence.

A generation is outside the inbox and outbox recovery for unreadable rows: each operation acts on
one generation the caller selects, and no intake, publication or release loop passes over
generations, so an unreadable row stalls only its own generation. Add and timeout rebuild the
retained definition under the generation lock. Add also rebuilds the contributor's own earlier
contribution, to compare a repeat, and counts the others without reading them, so its cost does not
grow with their content. What they cannot rebuild throws `InvalidDataException`, with any decoder or
constructor error as its inner exception, before anything is written. Timeout reads no
contributions, so it still closes a generation with an unreadable contribution when due. No
operation closes a generation without its definition. While its timeout signal is pending it can be
suppressed by its finite key; once released, the signal fails at its receiver under that inbox's
failure policy. Repairing or removing such a row is consumer SQL.

Consumers keep current-generation source locks, admission, threshold meaning, content readers,
business acceptance, schema and grants, rollout and evidence retention. Retain original keys and
content for the module lifetime; explicit removal ends protection. Before 1.0 a release may change
the stored format without reading contribution rows stored by an earlier Gloaming version
([0037](0037-pre-1.0-distribution.md#retained-data-before-10)); consumers still own readers for
their own contribution content.

## Consequences

One module concentrates repeated contribution, terminal and timeout atomicity without another
package or dependency. Provider tests cover adoption, rollback and recovery, and consumer-selected
required counts. Arrival reads no clock: the native lock winner determines terminal closure after
timeout eligibility. Strict business deadlines, FIFO, fairness and exactly-once external effects
are not supplied. The [owning contract](../../src/Gloaming.Messaging/docs/contributions.md) defines
supported setup and limits; the provider proofs establish it.
