# Lease fenced outbox failure accounting and operator retry

Date: 2026-10-21. Status: Implemented. Extends [ADR 0009](0009-module-owned-transactional-outbox.md).

## Context

Outbox publication occurs after its claim transaction commits. The inbox's retained lock
and savepoint protocol cannot make external publication atomic. Existing Attempts counts
committed claims, including abandonment and uncertain completion, and cannot supply a
publication-failure budget. An unrestricted retry write could overwrite a successor claim.

## Decision

Record publisher-exception observations only while the message's current token and
database-clock lease remain valid. Bound publication by the lease: the dispatcher cancels the
publisher's token after three quarters of the lease and records that publication as a failure,
so a publisher slower than the lease is charged and retried by policy instead of being
republished on every expiry ahead of later work. Acquire a row lock in a new short ReadCommitted
transaction, read counts, invoke consumer policy, and recheck the fence at the final UPDATE.
Completion likewise locks before its final expiry check. Never hold a database transaction
across publication. Completion errors never invoke publication-failure policy.

Keep Attempts unchanged in meaning; add lifetime/cycle failure counts, monotonic revision,
safe last-failure metadata, dead-letter state and operator retry evidence to the retained
outbox row. Consumer policy selects nonnegative delayed retry or dead-letter state. Omission
retains indefinite fixed-delay retry with durable observations. An observed exception does
not establish transport rejection; lost responses, cancellation and process death preserve
their uncertainty. A recorded failure is a result, not an exception: dispatch returns
FailureRecorded after the failure commits under the fence, or ClaimLost if the fence was already
lost, and logs the failure once. The optional worker polls again at once; the recorded retry
delay holds back that message, not the lane. An exception from dispatch means no durable outcome
is known.

Expose one store-keyed IOutboxDeadLetters for bounded metadata List/Get and route/message/
revision-conditional Retry on the caller's transaction. Retry changes eligibility and preserves the complete envelope,
Attempts and lifetime failure evidence. Keep the existing IInboxDeadLetters/public DTOs and
inbox storage intact. Inbox and outbox share one private keyset pager; each continuation is bound
to its store, mapped schema and table, lane and failure-code filter, so a position from another
table, lane or filter is rejected. No generic queue protocol or duplicate recovery interface is
introduced.

OutboxFailureAccountingException preserves publication/accounting errors. The optional worker
faults without another poll; native host supervision and consumer repair/restart govern
recovery. Consumer code owns classification, budgets, acceptance, admission, operator authority,
credentials, presentation and audit. Column grants do not enforce legal lifecycle transitions.

OutboxCompletionException reports unconfirmed completion after normal publication return,
retaining MessageId and the original InnerException. The optional worker faults without another
poll. Completion uncertainty never triggers publisher-failure accounting or a compensating write.
The caller's token governs the claim and the publisher. Once the publisher has returned or
thrown, completion and failure accounting run without it: cancelling them cannot undo the
publication or the failure and would only make a known outcome uncertain. Requested shutdown
therefore waits for these bounded writes, and the host's shutdown timeout still ends the process.

## Consequences

Forward consumer migrations and restricted-grant updates precede deployment. Old dispatchers
must stop before dead letters are used because they ignore the new predicate. Counts cap
committed observations, not every execution or accepted delivery. An obsolete publisher
can still accept externally after successor dead-lettering or operator retry; its database
writes remain fenced. Receiver deduplication is required.

Payload editing, completed-message replay and lease renewal are outside this capability.
See the [current family contract](../../src/Gloaming.Messaging/docs/outbox-recovery.md);
[completed-outbox retention](../../src/Gloaming.Messaging/docs/outbox-retention.md) has its own contract.
