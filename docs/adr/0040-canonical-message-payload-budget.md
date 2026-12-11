# 0040: Canonical message payload budget

Date: 2026-12-08. Status: Implemented.

PostgreSQL JSONB stores a JSON number as `numeric` and renders it in full positional form.
A raw payload such as `[1e131000, ...]` is small at intake and compact in storage, yet every
inbox, outbox or due-intent read renders about 131,000 digits per number. A few kilobytes of
input could therefore exhaust worker memory or PostgreSQL's 1 GB text limit on each read,
long after the sender was acknowledged. Depth admission
([0034](0034-durable-json-depth.md)) did not bound this.

## Decision

`IncomingMessage` and `OutgoingMessage` admit at most 1 MiB (1,048,576 bytes) of canonical JSON,
alongside the 64-container depth limit, and reject excess with the same `JsonException`. The
limit is one internal constant, not an option. Canonical size is the UTF-8 length of the JSONB
text rendering, computed from the parsed tokens: numbers count by their positional expansion
without materializing it, strings and separators count as JSONB output writes them, and input
whitespace is ignored. Duplicate object properties all count, so the approximation never
undercounts.

Admission applies at every envelope construction. Inbox intake, outbox and due-intent staging
and contribution registration receive envelopes constructed before any SQL runs, and a
contribution value is admitted when it is constructed, so every message and contribution
payload the library writes is admitted; this bounds what a later read renders. Inbox
processing, outbox dispatch, due-intent release and contribution additions and timeouts admit
an envelope again when they rebuild it from a stored row. That readback admission is a
consistency check: it rejects a row that another writer stored beyond the budget, but only
after PostgreSQL has rendered the row and the worker has read it in full, so it does not bound
that read. Recovery of inbox, outbox and due-intent rows that fail it is defined by
[0043](0043-unreadable-retained-envelope-recovery.md).

## Consequences

This is a breaking admission change. Before 1.0 no retained-data compatibility or migration is
supplied; an over-budget message row can only exist through direct SQL. Workflow ledgers are
separate payload types and remain consumer-bounded; contribution values follow the message rule
since [0048](0048-envelope-payload-admission.md). Event payloads
follow the same rule at append since [0042](0042-event-payload-admission.md), and audit details
at construction since [0045](0045-audit-details-admission.md). All apply it
through the [`Gloaming.Json`](../../src/Gloaming.Json/README.md) package
([0044](0044-json-admission-package.md)). Raw transport body limits remain consumer-owned. See the
[message contract](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission).
