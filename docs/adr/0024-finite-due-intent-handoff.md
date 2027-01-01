# 0024: Finite due intents and their handoff to the outbox

Date: 2026-10-24. Status: Implemented.

## Context

Modules schedule finite future work, such as a reminder, that they must be able to suppress until it
is handed off. They repeat the same mechanics (storing occurrences, suppressing them and releasing a bounded
batch into the outbox), while each keeps its own rules about which occurrence is still relevant. A table of
its own keeps the suppression and the identity of an occurrence apart from the outbox's retries and
message ID.

## Decision

The contract `IDueIntents<TStore>` and the shared sequence live in `Gloaming.Messaging`, and the
PostgreSQL, SQL Server and SQLite packages implement them without EF
([0050](0050-messaging-storage-seam.md)).

**Every operation writes at once on the caller's transaction and never commits.** The caller's change, once
it is written, and the due intent commit or roll back together, and no save guard is needed. The caller
supplies the due instants and the cutoffs of a release. The stores start no host or worker and take no lease,
and nothing is published while rows are locked. A consumer calls the release in a loop of its own, or registers
the optional [hosted worker](../../src/Gloaming.Messaging/Gloaming.Messaging.Hosting/README.md#release-due-intents) of `Gloaming.Messaging.Hosting`.

**A release copies the message inside the database.** It takes a bounded number of due occurrences, marks
them released and inserts their envelopes into the outbox, all in the caller's transaction. The envelope
never leaves the database, so a release neither checks it again nor applies the outbox's size budget. A
stored envelope that is no longer valid reaches the outbox, whose dispatcher dead-letters it
([0009](0009-transactional-outbox.md)), so it can't block the work behind it.

**A message ID that the outbox already holds fails the release**, on every attempt, until an operator
suppresses that occurrence by its key. Skipping it would hide a genuine reuse of the ID. A producer that
enqueued the same ID itself causes it. On SQL Server so does a caller that commits, instead of rolling back,
after a release was cancelled or timed out.

**Instants are whole microseconds in UTC**, and a finer one is refused rather than rounded.

**On PostgreSQL and SQL Server, suppression, release and retention need `ReadCommitted`.** Suppression waits
for a holder and decides on what it committed. Release and retention skip occurrences that another
transaction holds. At a stricter level on PostgreSQL they would fail on one that was changed after the
transaction's snapshot; SQL Server's `READPAST` isn't allowed at `Serializable`. Staging is a plain insert
and accepts any level.

**Retention compares the time of closing and not the due instant**, because an occurrence that was released
late could otherwise be deleted at once. Until the consumer deletes closed rows, their keys and message IDs
stay refused.

## Rejected

- **Rebuilding each envelope in .NET and enqueueing it.** It checks and measures a payload again that was
  already accepted, needs a scan that skips and logs rows it cannot rebuild, and can leave
  a due occurrence pending because an outbox has a smaller budget.
- **Staging the occurrence in the EF change tracker.** The outbox row was written at once but the
  occurrence only at the caller's save, so the two needed a save guard to stay together, and a
  caller without EF could not use them.
- **`ON CONFLICT DO NOTHING` on the outbox copy.** It would mark an occurrence released whose
  message was never enqueued.

## Consequences

- A released occurrence can't be recalled, so the receiver checks whether the work is still wanted, under
  its own lock.
- On PostgreSQL and SQL Server several releasers can share a scope and skip what another one holds. On
  SQLite they wait for the one write lock.
- A scope selects what a release takes and isolates no tenant. On PostgreSQL the consumer can restrict
  occurrences with row security.
- Consumers own calendars and recipients. A consumer that releases in a loop of its own also owns the polling
  and the commit; the hosted worker polls, and commits through the transaction source that the consumer
  registers.
- Recurrence ([0025](0025-bounded-recurring-intents.md)) is a separate choice.
- A release before 1.0 may change the stored form ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).

The [due intents guide](../../src/Gloaming.Messaging/docs/due-intents.md) has the setup, results and limits.
