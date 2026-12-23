# 0031: Native MAF state and visible conversation persistence

Date: 2026-10-29. Status: Implemented.

Provide optional native MAF persistence rather than adapting its graph/session protocol to
Gloaming's existing durable continuations. Checkpoints, working history and visible entries
have different retention/read semantics. Immutable full working-history snapshots let a
checkpoint reference its exact context; restoring an earlier branch must not load latest
conversation messages. Text storage deliberately preserves native JSON metadata order.

Keep lifecycle helpers EF-free, history independent of workflow execution, and visible
transcript storage MAF-free. Consumers select each mapping in their own context/schema and
serialize conversation writes. Each store saves its one row through a short-lived context from the
consumer's `IDbContextFactory`, on the caller's connection and in its current transaction, without
committing that transaction or saving the caller's own changes. The transcript requires the caller's
native transaction. The checkpoint and history stores also run without one: EF then commits each
write by itself, so a turn need not hold a database transaction and its row locks
across model calls; the consumer then serializes turns with a lock or lease that outlives one
save. Retained rows are immutable and the consumer's head decides which checkpoint
is current, so rows written by a failed turn are unreferenced rather than harmful. Advanced
in-memory state is discarded after rollback; external calls cannot be rolled back and have no
exactly-once guarantee.

This adds reusable native checkpoint/history and ordered transcript persistence. It adds no
agent runtime, graph DSL, scheduler, provider selection, business head/authorization model or
automatic retry. Generic visible envelopes retain explicit consumer type/version/payloads;
readable history and action/version admission remain module-owned. Snapshot copying trades
storage for direct restoration; pruning/incremental history and durable hosting are deferred.
See the [contracts and proof owners](../../src/Gloaming.Agents/README.md).

## Save coordinator registration

Each of the three EF packages maps records that implement `IPartitionedRecord`, and each mapping
declares the one shared `partitioned-records` save capability. A single
`AddPartitionedRecordsValidation<TContext>(partitionKey)` registers its tracked-save guard with
the [save coordinator](../../src/Gloaming.EntityFrameworkCore/README.md) for every partitioned
record the context maps, so a context admits one partition for all three. The save coordinator
is their only save integration; they expose no manual validator. Each package depends on
`Gloaming.EntityFrameworkCore`, which brings no AI, provider or other feature dependency.

The 200-character key bound and the retained-record rules that the three packages' mappings and
stores use are one public rule, `PartitionedRecords` and `IPartitionedRecord` in
`Gloaming.EntityFrameworkCore.CapabilityAuthoring`, which each package already references for
its mapping ([0049](0049-package-boundaries-without-friend-access.md)).

## Byte budgets

A reducer bounds the number of retained messages, not their size, and the provider accepts no
reducer at all. So each history store measures the UTF-8 bytes of the reduced snapshot's
serialized messages before staging it. A snapshot over the budget throws a typed exception, and
nothing is added or saved. The budget is a constructor option with a default of 8 MiB. Restoration
does not measure existing snapshots.

The default follows measurements of a consumer's reducer, a native sliding window that keeps up to
24 turns, compacts above 128K estimated tokens and preserves the newest two turns. That consumer admits
inputs up to the same token estimate. The measurements paired inputs at that limit with
64K-token outputs, twice the largest output limit of that consumer's agents that use this provider,
both sized by MAF's own token estimate; they did not model tool exchanges. Reduced snapshots
peaked at 1.8 MiB for JSON-shaped text, 3.0 MiB for quote-dense text and 4.5 MiB for text made
only of characters that MAF escapes. Turns of 8K input and 16K output characters stayed under
0.6 MiB for JSON-shaped text and 1.4 MiB for escape-only text. 8 MiB admits all of these with room
to spare, while unreduced 100-turn histories of the same maximum turns reached 75–225 MiB. A
smaller default would refuse, after the model call, turns that the consumer's own input admission
accepts.

The budget bounds one snapshot, not a conversation. Cumulative retention, quotas and pruning stay
consumer-owned, and incremental history remains deferred.

A workflow checkpoint is also an immutable full copy of state, written at every superstep, so the
checkpoint store applies the same kind of budget: it measures the UTF-8 bytes of each
checkpoint's JSON text before staging it, refuses a larger one with a typed exception and adds
nothing. The constructor option defaults to 8 MiB, and restoration does not measure. Measured on a
consumer: 2,034 checkpoints of at most 185 KiB (average 14 KiB). A criterion proposal whose pasted instruction was the
largest that consumer's
input admission accepts produced checkpoints of at most 1.51 MiB for ASCII text and 1.59 MiB for
text that MAF's checkpoint options escape as `\uXXXX`. Those checkpoints carry the turn's input
about three times; the history snapshot is stored separately and only referenced. 8 MiB admits
these with room for larger workflow state, so the default matches the history budget.
