# 0031: Native MAF state and visible conversation persistence

Date: 2026-10-29. Status: implemented for owner interface/implementation review.

Provide optional native MAF persistence rather than adapting its graph/session protocol to
Gloaming's existing durable continuations. Checkpoints, working history and visible entries
have different retention/read semantics. Immutable full working-history snapshots let a
checkpoint reference its exact context; restoring an earlier branch must not load latest
conversation messages. Text storage deliberately preserves native JSON metadata order.

Keep lifecycle helpers EF-free, history independent of workflow execution, and visible
transcript storage MAF-free. Consumers select each mapping in their own context/schema,
serialize conversation writes and own the native transaction. Stores flush tracked changes
without committing. Advanced in-memory state is discarded after rollback; external calls
cannot be rolled back and have no exactly-once guarantee.

This adds reusable native checkpoint/history and ordered transcript persistence. It adds no
agent runtime, graph DSL, scheduler, provider selection, business head/authorization model or
automatic retry. Generic visible envelopes retain explicit consumer type/version/payloads;
readable history and action/version admission remain module-owned. Snapshot copying trades
storage for direct restoration; pruning/incremental history and durable hosting are deferred.
See the [contracts and proof owners](../../src/Gloaming.Agents/README.md).

## Amendment 2026-12-10: save coordinator registration

Like the other packages with coordinator registrations, each of the three EF packages declares
a save capability in its mapping, and `Add…Validation<TContext>(partitionKey)` registers its
tracked-save guard with the [EF save coordinator](../../src/Gloaming.EntityFrameworkCore/README.md).
The manual validators stay for contexts that do not install the coordinator. Each package
depends on `Gloaming.EntityFrameworkCore`, which brings no AI, provider or other feature
dependency.

Within each package, one internal module owns the 200-character key bound and the retained-record
rules used by its mapping, store, manual validator and registration. The three modules are
deliberate copies under [0044](0044-json-admission-package.md): the packages share no other
Gloaming dependency, and publishing an append-only partition guard from the feature-independent
coordinator would add a reusable mechanism that no consumer has needed.
