# 0016: Event reactions before the save

Date: 2026-10-15. Status: Implemented.

## Context

One change must sometimes cause another in the same transaction, without the first object knowing the
second. What is useful for that is an ordered local capture and dispatch, and not a foundation for domain
models.

## Decision

`Gloaming.EventReactions` depends on the platform only, and `Gloaming.EventReactions.EntityFrameworkCore`
runs it as part of a save.

- **Any object can own a buffer of events.** There is no `AggregateRoot` base and no marker interface, and
  event types are ordinary records of the consumer.
- **Sources are selected explicitly**, tracked entities and scoped objects alike, without discovery by base
  type or property. A source that is missing from the registration is a mistake that nothing reports.
- **Reactions run one after another**, by exact event type, in the order in which events were raised across
  all sources. The number of calls is bounded, and buffers are emptied before their events are handled, so
  a failure needs a fresh operation.
- **The reactions run in the save coordinator, before one ordinary EF save.** The caller owns the
  transaction and commits.

## Consequences

Reactions are for required work inside one module's transaction. Work with a complex order belongs in
explicit application code, because a registration shows a route and not the dependencies. Work in another
module or after the commit belongs in Messaging.

No abstraction for deciders, store of business history or second event-sourcing model is added to justify the
package. Bulk writes and SQL bypass the reactions.

See the [dispatch order](../../src/Gloaming.EventReactions/Gloaming.EventReactions/README.md#how-a-dispatch-runs)
and the [save integration](../../src/Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md#saving-and-recovery).
