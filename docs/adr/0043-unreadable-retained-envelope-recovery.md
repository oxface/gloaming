# ADR 0043: Recovery when a retained message envelope cannot be rebuilt

Date: 2026-12-09. Status: Implemented.

[ADR 0040](0040-canonical-message-payload-budget.md) continues to apply at every envelope
construction. Privileged SQL can retain values outside that contract. A deterministic decode or
admission failure must not roll back every claim, retry forever by default, or prevent suppression.
Native provider, storage and commit failures are not evidence of envelope rejection.

- **Inbox:** Take the existing [delivery row lock](0018-serialized-inbox-failure-recovery.md).
  A delivery that cannot be reconstructed cannot populate `InboxFailure`, so no failure policy is
  consulted, and no local work has run, so there is nothing to roll back. Dead-letter the row with
  `materialization-failed` under that lock, as the outbox does: the same retained values fail again
  on every selection, and operator retry restarts the row after repair.
  Receipt-generation/revision-conditional retry is unchanged.
- **Outbox:** Commit the claim before reconstruction. Apply `materialization-failed` dead-letter
  accounting under the same final token/expiry check as a publisher failure
  ([ADR 0019](0019-lease-fenced-outbox-dead-letters.md)). There is no envelope or publisher observation
  to classify, so bypass publication policy. A failed accounting write uses the existing supervision
  exception; its `PublicationFailure` property also carries rebuild errors.
- **Due intents:** Keep the caller-owned [locked handoff](0024-finite-due-intent-handoff.md). A bounded
  scan skips unreleasable candidates with a warning and leaves them Pending; an all-invalid selection
  fails with the first occurrence identity. Suppress by complete key without an envelope admission
  check. The record maps the payload as jsonb text, which the provider never parses, so it reads
  every retained occurrence and suppression stages it like any other. Never automatically cancel an
  occurrence on failed release.

Contribution sets and recurring intents are outside this recovery. Each of their operations acts
on one generation the caller selects, and no intake, publication or release loop passes over
them, so an unreadable row stalls only its own generation. An operation that cannot rebuild a
retained contribution-set definition, contribution or recurrence progress throws
`InvalidDataException`, with any decoder or constructor error as its inner exception, before it
stages anything. Stopping a recurring generation reads neither its definition nor its progress,
and a contribution timeout reads no contributions. No operation closes a contribution generation
without its definition, but its finite timeout can be suppressed by key while it is pending; a
released signal fails at its receiver under that inbox's failure policy. Repairing or removing
such a row is consumer SQL.

No new storage state, migration, retained-data compatibility path or operator authority. Retry
preserves the retained envelope, so retry without repair can fail again. See the current
[inbox](../../src/Gloaming.Messaging/docs/inbox-recovery.md),
[outbox](../../src/Gloaming.Messaging/docs/outbox-recovery.md),
[due-intent](../../src/Gloaming.Messaging/docs/due-intents.md),
[contribution](../../src/Gloaming.Messaging/docs/contributions.md#save-recovery-and-deployment) and
[recurrence](../../src/Gloaming.Messaging/Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md#calendar-compatibility-cancellation-and-deployment)
contracts.
