# 0024: Retained finite occurrences and atomic outbox handoff

Date: 2026-10-24. Status: Implemented.

## Context

Modules schedule finite future work, such as a reminder, that they must be able to cancel until it
is handed off. They repeat the same mechanics, occurrence storage, suppression before handoff and
bounded atomic release into the outbox, while each keeps its own generation and relevance policy.
A separate journal keeps cancellation and the occurrence's identity apart from retry eligibility and
the delivery ID.

## Decision

The contract, `IDueIntents<TStore>`, and the `DueIntents<TStore>` base with the shared admission and
decisions live in `Gloaming.Messaging`. A database package derives the sealed store that issues the
SQL ([0050](0050-messaging-storage-seam.md)): `PostgresDueIntents<TStore>` in
`Gloaming.Messaging.Postgres` and `SqliteDueIntents<TStore>` in `Gloaming.Messaging.Sqlite`. Neither
needs EF. SQL Server follows after 0.4.0 ([0050](0050-messaging-storage-seam.md#scope)).

**Every operation writes at once on the caller's transaction and never commits.** The caller's own
change, once it is written, and the due intent therefore commit or roll back together. A change
still waiting in an EF change tracker is not written: save it before the commit.
No row is staged in a change tracker, so there is no save guard. If an operation throws, the caller
rolls back. No expiring claim or publication happens while row locks are held, and there is no host
or worker. The caller supplies the due instants and release cutoffs; the database's clock supplies
only the closing time of a released or cancelled row.

**Release is one database step.** PostgreSQL selects up to the caller's maximum of pending
occurrences with `FOR UPDATE SKIP LOCKED`, marks them released and copies their envelopes into the
outbox in one statement. SQLite does it in two statements under its one write lock, so releasers
wait for each other and skip nothing. The envelope never leaves the database, so release neither
[re-admits](0034-durable-json-admission.md) it nor applies the outbox's size budget. A stored
envelope that current admission rejects, which only another writer can leave, reaches the outbox,
where the dispatcher dead-letters it ([0009](0009-transactional-outbox.md)). It cannot block the
work behind it.

**A delivery ID that the outbox already holds fails the release**, on every attempt, until an
operator suppresses that occurrence by key. Skipping it would hide a genuine reuse of the ID. Only a
producer that enqueued the ID itself can cause it.

Instants are UTC at whole microseconds; finer ones are refused rather than rounded. Staging is a
plain insert, so a reused key or delivery ID surfaces as the driver's unique violation. On
PostgreSQL staging accepts any isolation level. Suppression and release need ReadCommitted, because
they decide on what a transaction they waited for committed.

Scope is an opaque technical selection, independent of envelope tenancy. Restrict occurrences with
consumer-deployed row security, which PostgreSQL applies before the batch limit. Terminal rows are
kept, and their identifiers refused, until the consumer deletes them with the retention operation;
there is no TTL. Its cutoff compares the closing time, as outbox retention compares the dispatch
time: by the due instant, a row released late could be deleted at once. Before 1.0 a release may
change the stored form without reading earlier rows
([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).

## Rejected

- **Rebuilding each envelope in .NET and enqueueing it.** It re-admits and re-measures a payload
  that was already admitted, needs a scan that skips and logs rows it cannot rebuild, and can leave
  a due occurrence pending because an outbox has a smaller budget.
- **Staging the occurrence in the EF change tracker.** The outbox row was written at once but the
  occurrence only at the caller's save, so the two needed a save guard to stay together, and a
  caller without EF could not use them.
- **`ON CONFLICT DO NOTHING` on the outbox copy.** It would mark an occurrence released whose
  message was never enqueued.

## Consequences

Suppression cannot recall released work. Receivers still establish admission and check current
source, generation and relevance under their own concurrency protocol. Consumers own calendars,
recipient decisions, polling and the commit. Recurrence ([0025](0025-bounded-recurring-intents.md))
and workflow deadlines stay separately selected mechanisms. The
[owning contract](../../src/Gloaming.Messaging/docs/due-intents.md) defines setup and limits.
