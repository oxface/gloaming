# ADR 0008: Native optimistic aggregate rebuilding

Date: 2026-10-07. Status: Implemented. Replaces cooperative pre-read admission
and the earlier two-phase append surface. The aggregate bookkeeping contract and required
transactional inline state remain.

Add an application-managed Guid ConcurrencyStamp on the stream header alongside the native
Version concurrency token. Every append and full rebuild changes the stamp. Repair preserves
retained facts, event version and recorded timestamps. EF retains observed original tokens in
its UPDATE predicates, so a same-version repair invalidates a writer's stale decision, append
invalidates a repair that has read but not yet saved, and competing repairs have one winner.
Any already-issued state or event SQL remains inside the consumer's explicit transaction and
must roll back after failure.

Use native optimistic conflicts rather than cooperative pre-read admission. Operations can
load concurrently and lose at save. Consumers must dispose/reload/redecide after failure; they
may add operational exclusion when needed. Neither this mechanism nor the previous gate undoes
bad commands already committed or fences writers bypassing the model/transaction contract.

Writing and maintenance are independent scoped implementations. The store requires its event
and aggregate-state mappings, not a history reader or maintenance configuration. The public
rebuilder uses consumer full-prefix reading and effect-free evolution, then applies state to the
native EF unit of work and saves it inside the caller's transaction. Remove public prepared
handles and the advisory-lock provider package. Commit remains consumer-owned, as do an
append's save and commit.

The rebuild owns its save so that nothing runs between staging a repair and saving it. The
save guard accepts inline state that changes without appended events only while that save runs,
and only when the context tracks nothing but the rebuild's header and state. No public bypass or
reusable permit framework is introduced, and the guard reads no stored values: there is no
staged proposal to verify, lease to pin or failure latch.

The shared EF package references Relational and DI abstractions without a provider dependency.
Rebuilding and its save are proven on PostgreSQL, SQL Server and SQLite. A competing writer
that wins the stream is proven only on PostgreSQL and SQL Server, because SQLite admits one
writer at a time ([database support](../compatibility.md#database-support)). ADR 0028
subsequently adds a separately selected committed feed/projection protocol with its own native
write-lock cost; it changes neither this adapter's
dependencies nor optimistic rebuilding. Scheduling, scaling, retry/window policy, upcasting and
secondary projection workers remain separate selections with their own contracts. State-stored
adopters need no event-sourcing dependency.

See the [current consumer contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md) and its native provider tests.
