# 0023: Explicit logical command receipts in native PostgreSQL transactions

Date: 2026-10-23. Status: Implemented.
The [package contract](../../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md)
owns exact setup, supported model, failure and deployment obligations.

## Context

Several HTTP deliveries or operator requests can represent one logical action. Delivery IDs,
entity IDs and current workflow progress do not identify that action. An uncertain submission
or old compensation retry must recover its original accepted result without making a new decision.
A separately committed claim can strand unfinished work; a uniqueness check only at commit
cannot serialize the preceding business decision.

## Decision

Use an independently selected EF/PostgreSQL package with explicit Acquire/Retain operations.
A full scope/operation/GUID key takes a transaction advisory lock before comparing retained
input. Equal retained input exposes the original opaque versioned result; different input
conflicts. A new accepted decision stages one immutable receipt beside its business changes.
The consumer executes, saves and commits in its original ReadCommitted transaction.

The fixed six-column record, ordinal key/input meanings and documented V1 lock frame are
compatibility commitments. Native schema/table/column placement and migrations remain consumer
choices within that supported model. Future releases must preserve storage/coordination or
provide an explicit compatible upgrade; rolling writers cannot silently change lock framing.

Retain evidence for module lifetime without an automatic TTL. Explicit owner removal ends
duplicate protection. Consumers must retire admission before removing evidence when repeating
old actions would be forbidden. Result format/readers and sensitive-data policy belong to them.

## Consequences and limits

The library owns same-key serialization, comparison, immutable staging and tracked-save guards.
Consumers own authentication/authorization, logical identity, payload meaning, result readers,
context lifetime, native credentials, migrations, save/commit and failure reconciliation.
There is no handler runtime, chosen serializer, mandatory host or Messaging dependency.

An unchanged tracked proposal is not evidence that its receipt was saved. Before allowing a
later save, validation reads its native stored values in the original transaction and compares
the complete retained record. This preserves valid repeated saves while rejecting premature
acceptance and an insert undone by savepoint rollback. The native key read ignores EF query
filters; database permissions/RLS still apply. Registered async saves use cancellable async IO;
the explicit synchronous guard retains its synchronous behavior. No public lifecycle hook or
generic save-coordination mechanism is introduced.

The independent receipt suite exercises this boundary in process against PostgreSQL: the current
V1 lock vector, explicit rollback and an ambiguous commit recovered from a fresh context.
Unknown result formats must never cause re-execution. This does not supply HTTP response replay,
safe pruning with permanent protection, cross-database atomicity or exactly-once external effects.
See the [package contract](../../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md).

## Amendment 2026-12-08: no pre-1.0 retained-data compatibility

Before 1.0, the record shape and V1 lock frame are the current protocol, not a commitment that
later releases read receipts stored by an earlier Gloaming version or coordinate with its writers.
A release that changes either states the change in the changelog's breaking changes; consumers
migrate or drain. The literal retained V1 row test was removed. An in-process test of the current
V1 lock vector proves the current protocol. The independent suite kills no process: PostgreSQL
itself releases a dead session's lock and rolls back its transaction. See
[0037](0037-pre-1.0-distribution.md#amendment-2026-12-08-no-pre-10-retained-data-compatibility).
