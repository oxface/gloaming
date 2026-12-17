# 0027: Technical contribution completion

Date: 2026-10-24. Status: Implemented.

## Context

Independent replies need retained named content, duplicate comparison and one terminal technical
outcome across concurrent arrivals and timeout. Consumers own participant and quorum choices,
authorization, business approval and relevance. The owner selected these technical mechanics; the
single-pending-request continuation runner ([0014](0014-bounded-durable-continuations.md)) remains
independently usable.

## Decision

Contribution sets live in `Gloaming.Messaging.EntityFrameworkCore.Postgres` beside due intents and,
like them, run on PostgreSQL through EF only ([0050](0050-messaging-storage-seam.md)). An immutable
complete work generation retains explicit expected contributor identities, a consumer-selected
required distinct count and original completion and optional timeout envelopes. Native row locks
serialize cooperating arrivals and timeout. The selected count stages one completion notice; an
eligible explicit timeout may win first. A technical count is not a weighted, permission or
approval policy engine.

Caller-owned native ReadCommitted save and commit retain head progress, immutable content and one
terminal outbox notice atomically; the notice is inserted through the module's outbox at once on
the context's transaction. Optional timeout composes finite intents
([0024](0024-finite-due-intent-handoff.md)), with pending signal suppression and receiver relevance
checks for already released work. No worker, clock or generic workflow graph is added. The save
guards catch suppressed, detached, prematurely accepted and savepoint-reverted participants through
[staged participation](0047-shared-staged-participation.md).

The roster and original terminal envelopes are stored as versioned JSONB, so registration validates
their native representation. Contributions retain an opaque name, version and JSONB payload.
Producer payloads and templates pass [durable JSON admission](0034-durable-json-admission.md) before
they are accepted, so JSONB's collapse of repeated property names cannot make an exact retry
conflict or invalidate genuine stored evidence.

A generation is outside the inbox, outbox and due-intent recovery for unreadable rows: each
operation acts on one generation the caller selects, and no intake, publication or release loop
passes over generations, so an unreadable row stalls only its own generation. Add and timeout
rebuild the retained definition under the generation lock, and Add also rebuilds every retained
contribution; one they cannot rebuild throws `InvalidDataException`, with any decoder or constructor
error as its inner exception, before anything is staged. Timeout reads no contributions, so it still
closes a generation with an unreadable contribution when due. No operation closes a generation
without its definition. While its timeout signal is pending it can be suppressed by its finite key;
once released, the signal fails at its receiver under that inbox's failure policy. Repairing or
removing such a row is consumer SQL.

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
