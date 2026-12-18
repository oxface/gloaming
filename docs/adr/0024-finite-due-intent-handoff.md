# 0024: Retained finite occurrences and atomic outbox handoff

Date: 2026-10-24. Status: Implemented.

Personnel reminders and Growth preparation repeat occurrence storage, pre-handoff suppression and
bounded atomic outbox release while keeping different generation and relevance policy. Those
mechanics live in `Gloaming.Messaging.EntityFrameworkCore.Postgres`, which adds no clock, host,
serialization, tenancy or command-receipt dependency. Due intents run on PostgreSQL through EF only
([0050](0050-messaging-storage-seam.md) leaves SQL Server, SQLite and the non-EF path to their own
decision). A separate journal keeps cancellation and retained occurrence identity distinct from
retry eligibility and delivery ID.

Stage, Suppress and Release use caller-owned native ReadCommitted transactions and explicit UTC
microsecond instants. Release holds pending occurrence locks through commit, inserts the original
envelope into the module's outbox in the same database at once on the caller's transaction, and
stages the lifecycle change for the same commit. The save guard verifies the occurrence, including
native stored evidence for unchanged proposals, through
[staged participation](0047-shared-staged-participation.md). No expiring claim or external
publication happens while these locks are held. This favors bounded, checkable handoff over a
supplied scheduler runtime or hidden business execution.

Privileged SQL can retain an envelope that current [admission](0034-durable-json-admission.md)
rejects. Such a row must not block healthy work behind it or prevent its own cancellation, and a
failed release never cancels an occurrence automatically. A bounded scan of at most 100 candidates
skips an occurrence it cannot release, logs a warning with its schedule and occurrence IDs and
leaves it Pending. Release enqueues the payload without the whitespace PostgreSQL adds when it
renders the stored value, and skips an occurrence whose payload the outbox refuses as longer than
its budget the same way. When none of the selected candidates can be released, the operation
fails with
`InvalidDataException` identifying the first invalid occurrence; the consumer suppresses it by
complete key or repairs it. Suppression checks identity and lifecycle, not envelope admission. The
record maps the payload as jsonb text, which the provider never parses, so it reads every retained
occurrence and stages any cancellation like any other.

Scope is an opaque technical selection independent of optional envelope tenancy. The fixed complete
key, unconditional delivery-ID uniqueness, lifecycle numbers and provided storage mapping are the
stored protocol; before 1.0 a release may change it without reading earlier rows
([0037](0037-pre-1.0-distribution.md#retained-data-before-10)). Retain terminal evidence for the
module lifetime; there is no automatic TTL or identifier reuse. Consumer migration authority owns
deployment and grants; a restricted module worker is distinct from tenant RLS or business
permission. Occurrences accept no EF query filters, because release limits its batch in SQL before
EF could filter it; restrict them with consumer-deployed RLS.

Suppression cannot recall released work. Receivers still establish admission and check current
source, generation and relevance under their own concurrency protocol. Consumers own calendars,
recurrence anchors, recipient decisions, polling and the final save and commit. Recurrence
([0025](0025-bounded-recurring-intents.md)) and workflow deadlines stay separately selected
mechanisms rather than meaning inferred from an occurrence. The
[owning contract](../../src/Gloaming.Messaging/docs/due-intents.md) defines setup, the supported
model and limits.
