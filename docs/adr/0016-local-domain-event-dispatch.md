# 0016: Composable event capture and reactions before native save

Date: 2026-10-15. Status: Implemented.

Provide platform-only Gloaming.EventReactions and optional Gloaming.EventReactions.EntityFrameworkCore.
The useful capability is ordered local capture/dispatch, not a Domain or DDD foundation. Consumers
compose PendingEvents into any object, use an operation sink or forward facts from a pure model.
No AggregateRoot base or mandatory event marker is supplied. Event types remain ordinary consumer
records, including value records.

EF registration selects tracked buffers through CollectFrom<TEntity>(selector) and other scoped
buffers through CollectSources<TSource>(), a scoped IPendingEventSource that the core dispatcher
also takes. There is no base-type or property discovery.
Missing source registration is a consumer integration omission, not something a tracker mirror fixes.
Model requirements remain stable metadata; scoped providers/handlers stay outside cached models.

Retain exact-type serial reactions, bounded cascades, capture order across participating sources and
clear-before-handling. Use the save coordinator's preparation/change detection/validation
before one native save. Both sync and async paths exist; sync rejects async-only reactions. The caller
owns the active transaction and commits after saving returns. Any failure requires a fresh operation.

Use bounded reactions for required atomic intra-module work and explicit application orchestration for
complex dependencies. Registration is routing rather than a business dependency graph. Do not add
a decider abstraction, business-history store or another event-sourcing model to justify this package.
Those need separate consumer evidence. Durable saga state remains module-owned; the
[local module delivery consumer](../../samples/Wholesale/Worker/Local/README.md) separately
exercises retained intake and recovery across module commits.

The caller retains transaction and native save ownership. Callback/bulk-write bypasses
remain explicit limits. See the [dispatch order](../../src/Gloaming.EventReactions/Gloaming.EventReactions/README.md#how-a-dispatch-runs)
and [save integration](../../src/Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md#saving-and-recovery).
