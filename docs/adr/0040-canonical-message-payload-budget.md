# 0040: Canonical message payload budget

Date: 2026-12-08. Status: accepted; implemented for owner review.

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

Admission applies wherever an envelope is constructed, including due-intent release and
contribution completion into the outbox. PostgreSQL inbox processing and outbox dispatch
rematerialize their own retained rows without reapplying the budget, so rows retained before
it still process or dispatch, and a budget change cannot make one block its queue.

## Consequences

This is a breaking admission change. Retained rows are not rewritten; operators find
over-budget rows with `octet_length(payload::text) > 1048576` and drain, dead-letter or delete
them. Workflow ledgers, contribution values, events and audit JSON are separate payload types
and remain consumer-bounded. Raw transport body limits remain consumer-owned. See the
[message contract](../../src/Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission)
and the
[migration note](../../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#payload-budget-and-retained-rows).
