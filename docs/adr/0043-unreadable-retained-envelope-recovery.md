# ADR 0043: Recovery when a retained message envelope cannot be rebuilt

Date: 2026-12-09. Status: implemented for maintainer review.

[ADR 0040](0040-canonical-message-payload-budget.md) continues to apply at every envelope
construction. Privileged SQL can retain values outside that contract. A deterministic decode or
admission failure must not roll back every claim, retry forever by default, or prevent suppression.
Native provider, storage and commit failures are not evidence of envelope rejection.

- **Inbox:** Take the existing [row-lock and savepoint path](0018-serialized-inbox-failure-recovery.md).
  A delivery that cannot be reconstructed cannot populate `InboxFailure`. Add the default interface
  method `IInboxFailurePolicy<TDbContext>.DecideMaterializationFailure(InboxMaterializationFailure)`
  on the same keyed policy. It receives the retained identity, error and proposed counts, rather than
  a fabricated message. Its default (also used without a policy) dead-letters with
  `materialization-failed`; applications can override it with the existing decision types. Existing
  implementations and receipt-generation/revision-conditional retry are unchanged.
- **Outbox:** Commit the claim before reconstruction. Apply `materialization-failed` dead-letter
  accounting under the same final token/expiry check as a publisher failure
  ([ADR 0019](0019-lease-fenced-outbox-dead-letters.md)). There is no envelope or publisher observation
  to classify, so bypass publication policy. A failed accounting write uses the existing supervision
  exception; its `PublicationFailure` property also carries rebuild errors.
- **Due intents:** Keep the caller-owned [locked handoff](0024-finite-due-intent-handoff.md). A bounded
  scan skips unreleasable candidates with a warning and leaves them Pending; an all-invalid selection
  fails with the first occurrence identity. Suppress by complete key without an envelope admission
  check. When JSONB cannot materialize into the tracked record, use a conditional state-only write
  in the same transaction. Never automatically cancel an occurrence on failed release.

No new storage state, migration, retained-data compatibility path or operator authority. Retry
preserves the retained envelope, so retry without repair can fail again. See the current
[inbox](../../src/Gloaming.Messaging/docs/inbox-recovery.md),
[outbox](../../src/Gloaming.Messaging/docs/outbox-recovery.md) and
[due-intent](../../src/Gloaming.Messaging/docs/due-intents.md) contracts.
