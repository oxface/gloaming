# ADR 0018: Serialized inbox failure accounting and conditional operator retry

Date: 2026-10-18. Status: Implemented. Supervision and dead-letter refinements
follow the same protocol. Receipt-generation refinement is in
[ADR 0020](0020-inbox-expiry-and-receipt-generations.md). The
[2026-12-12 amendment](#amendment-2026-12-12-dead-letter-column-name) replaces the retained
physical column name.
See the [current contract](../../src/Gloaming.Messaging/docs/inbox-recovery.md).

The existing post-transaction pending-only retry update protects successor completion but
cannot safely own counters/dead-letter state alongside newer pending failures or operator redrive.
Reading a revision inside an attempt that fully rolls back does not establish durable attempt
identity: competing failed attempts can observe the same committed revision.

Retain native PostgreSQL row exclusion. Processing runs in the caller's transaction. Acquire the
delivery lock before a savepoint, execute local handling and completion after it, and on a
handler or completion failure roll local work back to that savepoint. The surviving transaction
retains the original inbox lock and holds only confirmed failure accounting and the consumer's
retry/dead-letter state decision, which the caller's commit makes durable. A retained
envelope that cannot be rebuilt runs no local work and needs no savepoint or consumer decision; it is
dead-lettered under the same lock with a fixed code
([ADR 0043](0043-unreadable-retained-envelope-recovery.md)). Failed tracked proposals are discarded.
There is no later accounting transaction, expiring inbox lease or public claim protocol.

Cancellation of the handler or its save, transaction loss and process death can leave no
recorded failure. Once the handler's outcome is known, rollback to the savepoint, accounting
and completion ignore the caller's token, and so does the EF adapter's commit of the step:
cancelling them could only turn that
outcome into an uncertain one. Counts mean committed failure observations, not all executions.
Commit response loss is ambiguous; do not issue compensating failure writes after attempting
completion/accounting commit. Fresh retained state governs the next operation. A recorded
failure is a result: processing returns FailureRecorded after recording the failure, for the
caller to commit, and logs the failure once (an envelope that cannot be rebuilt by message ID
only). After a confirmed commit the optional worker polls again at once while the recorded
retry delay holds back that delivery; a zero delay makes it eligible again at once. An exception from processing
means no outcome is known, and the caller rolls back.

InboxFailureAccountingException distinguishes an accounting failure within the step. It derives
from AggregateException and retains delivery identity and both original errors. The optional
inbox worker faults without polling again for that exception or for a transaction delegate
exception after the step returns FailureRecorded. A rejected commit leaves accounting unwritten;
a lost response is ambiguous. The worker surfaces the original delegate error. Native host
supervision applies the consumer's configured response; the library installs no host-wide setting.
Consumer alerting,
repair and restart remain required. Stopping does not establish progress for unrelated messages
or count unrecorded crashes.

A separately registered typed recovery operation conditionally changes only an unprocessed,
dead-lettered delivery at the observed receipt generation and revision. It preserves the entire envelope and lifetime
failure count, resets cycle failures and records redrive count/time. Revision increments on
failure, completion and redrive prevent old requests reopening a later dead-letter state. PostgreSQL
locking and condition rechecks arbitrate competitors.

Consumers own scoped keyed failure policy, classification/codes/budgets, producer/tenant admission,
operator authentication/authorization, presentation and audit. No Access/Tenancy/ActorIdentity
dependency or generic management framework is introduced. Optional worker composition remains.
Old processors must stop before dead-letter state is used; consumer migrations and restricted grants
precede deployment. Outbox recovery, retention, payload editing and schema evolution are excluded.

This supersedes ADR 0010's separate retry-write implementation, while preserving retained intake,
deduplication, independent module commits and atomic successful local handling.

IInboxDeadLetters supplies bounded metadata list/detail and conditional retry on the caller's
transaction.
DeadLetter/DeadLetteredAt are public lifecycle names; the native quarantined_at column remains
compatible with existing migrations. Live keyset paging uses database timestamp/UUID order,
grants no authority and reserves no work. Consumer auth/RLS, repair and restart remain explicit.
Consumer migrations create the lookup index.

## Amendment 2026-12-12: dead-letter column name

DeadLetteredAt maps to the `dead_lettered_at` column, the name the outbox already uses. This
replaces "the native quarantined_at column remains compatible with existing migrations". Before
1.0, Gloaming-owned stored formats change without retained-data compatibility
([0037](0037-pre-1.0-distribution.md#amendment-2026-12-08-no-pre-10-retained-data-compatibility));
consumers rename the column in their own migration. PostgreSQL carries the rename into the
lookup index and check constraints, and the lookup index's generated name changes with it.
