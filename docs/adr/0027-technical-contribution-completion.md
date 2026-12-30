# 0027: Technical contribution completion

Date: 2026-10-24. Status: Implemented.

## Context

A module that waits for several independent replies must store named content, compare repeats and reach one
final outcome, while arrivals and a timeout compete. Who takes part, what a quorum means, authorization and
approval are the consumer's. The mechanics are the same for every consumer, so the library owns them. A
workflow ([0014](0014-bounded-durable-continuations.md)) waits for one request at a time and doesn't cover
them.

## Decision

The contract `IContributionSets<TStore>` and the shared sequence live in `Gloaming.Messaging`, and the
PostgreSQL and SQLite packages implement them without EF ([0050](0050-messaging-storage-seam.md)). There is
[no SQL Server store](0050-messaging-storage-seam.md#scope).

**A set is an immutable definition**: the expected contributors, the number required, the completion message
and an optional timeout with its messages. The number is a technical count and not a policy for weights,
permissions or approval.

**The database's lock on the set decides the one outcome.** Arrivals and the timeout wait for each other, and
whichever closes the set enqueues its one message. A contribution can still complete a set after the due
instant if no timeout has closed it. The database clock records when the set closes.

**Everything is written at once on the caller's transaction**, so progress, content and the final message
commit together, without a save guard. The set uses the module's `IOutbox<TStore>` for its messages and
`IDueIntents<TStore>` for its timeout signal. The final message is enqueued before the set's other writes,
so an outbox that refuses its size leaves nothing written. A signal whose row is gone doesn't keep the set
open.

**Payloads pass the [JSON admission rule](0034-durable-json-admission.md) before they are accepted.** JSONB
collapses repeated property names, and without the rule an exact retry could conflict with its own stored
content.

**An unreadable set stops only itself**, because every operation acts on one set that the caller selects.
Adding and timing out fail before anything is written when they can't read the definition. Other
contributors' content is counted and not read, so the cost of adding doesn't grow with it, and one
unreadable contribution doesn't prevent the outcome. Repairing a row is the consumer's SQL.

## Consequences

- PostgreSQL requires `ReadCommitted` for adding and timing out.
- The receiver of a timeout signal checks that the work is still relevant, because a released signal can't
  be recalled. A strict deadline is the consumer's check.
- Sets are kept for the module's lifetime. Removing one ends the recognition of repeats.
- No worker, order, fairness or exactly-once external effect is supplied.
- A release before 1.0 may change the stored form ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).
  Readers for the contributions' own content stay with the consumer.

The [contribution guide](../../src/Gloaming.Messaging/docs/contributions.md) has the setup, results and
limits.
