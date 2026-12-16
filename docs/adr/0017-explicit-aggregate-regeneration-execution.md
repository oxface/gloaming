# ADR 0017: Explicit aggregate regeneration execution

Date: 2026-10-17. Status: Implemented. Extends the optional maintenance capability
in ADR 0008 with explicit native scope-factory integration. Native optimistic
concurrency and the direct rebuilder's save inside its caller's transaction remain unchanged.

Provide `AggregateRegenerator<TAggregate,TContext>` in the existing EventSourcing EF package.
An explicit call delegates one complete maintenance operation: fresh scope/context per attempt,
a native transaction that requests read committed (SQLite runs that request serializable and
reports it so), provided full replay and its save, commit, disposal, bounded
recognized conflict retries and a typed terminal result. No new provider, scope-factory
protocol, hosted service, scheduler, queue, lease or transaction-adoption mechanism.

Keep the provided rebuilder independently usable inside a transaction whose caller commits.
Ordinary reads/writes retain strict inline-state behavior. Optional execution has
an explicit typed context, which the provided rebuilder must use; the executor commits only that
context's transaction. Its native scope factory must return scopes with any already-authorized
immutable consumer context established before native dependencies resolve. Inventory owns that
factory decoration and failure cleanup. There is no per-call initialization callback or required
actor/tenant package or module Contract.

Replay reads the filtered header and its inline state in one statement, so no append can commit
between them. State ahead of its header is therefore persisted corruption and fails the attempt
without retry. Only a failed rebuild save that `EventStreamConflicts` classifies as a lost stream
race, with every entry in the attempt's own context, is retried: a stale header token or a lost
insert of missing state. `EventStreamConflicts` recognizes the lost insert by its SQLSTATE, which
SqlClient does not report, so on SQL Server that attempt fails without a retry. Arbitrary
constraints and concurrency in other contexts are not retried.

Report terminal outcomes after cleanup. Acknowledged completion remains known even when cleanup
fails, with that diagnostic retained. Once commit begins, an acknowledgment failure/cancellation
is indeterminate and is not automatically retried. The executor reports no intermediate progress:
an operation on one stream needs only its terminal result, which carries the attempt count and
error. Consumers format that result; Inventory's CLI prints one line from it. Restart
explicitly replays from retained history, without external side effects or a resumable
checkpoint.

The consumer owns target/admission, retry values, outcome presentation, scheduling,
consistent reducer rollout and pause/drain policy. Full-prefix materialization and uninterrupted
synchronous evolution remain bounded-scope limitations; no large-stream or mixed-version rollout
guarantee follows. See the [execution contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md).
