# 0011: Explicit audit in the transaction of the change

Date: 2026-10-09. Status: Implemented.

## Context

Some accepted changes need a lasting record of who did what. Such a record must exist exactly when the
change does. Which changes need one, what may be disclosed and how long it is kept are business decisions.

## Decision

The optional package `Gloaming.Auditing.EntityFrameworkCore` stages an entry on the consumer's context, in
the transaction that owns the change. The consumer calls `Stage` explicitly, saves and commits. Nothing
is derived from the change tracker, and the library begins, saves, commits and retries nothing.

The entry carries the attribution of `Gloaming.ActorIdentity`, so that a person, a system and an anonymous
actor stay distinct without a second identity model. There is no fallback to an ambient actor, clock or
tenant: the consumer supplies them, usually in a wrapper of its own. Correlation and trace IDs are
diagnostic data and not fields of a business audit. Subject key and tenant key are optional.

## What the save guard refuses

The guard refuses exactly two things: a tracked entry that is modified or deleted, and an unsaved entry when
the active transaction is not the one that staged it. It reads tracked state only and never queries the
database.

The first refusal protects only against the consumer's own code. A guard may do that only where what the
application may not do is [the capability's own subject](../conventions/library-design.md#library-test), and
it is the subject of an audit trail: application code does not quietly edit it through EF.

The second protects against more. The trigger can be a lost database session: EF's retry runs the operation
again on the same context, which still tracks the entry of the failed attempt. Without the refusal the retry
commits two entries for one change, and a context that is used again after a rollback stores an entry whose
change was never saved.

The guard doesn't check that an added entry came from `Stage` or still equals the staged one. Only the
consumer's own code in its own transaction could cause either.

## Rejected alternatives

- **Reading saved entries back before each later save,** to notice that a rollback to a savepoint undid one
  or that EF accepted one without saving it. Both are the consumer's own code in its own transaction. The
  read needs a `SELECT` right that a role which only writes audits doesn't have, and it costs a query per
  saved entry per later save. Comparing the columns as well would turn a legal column type, such as a rounded
  `numeric`, into a failure of every later save.
- **A public API for capabilities that stage rows,** with a pinned transaction, a failure latch and stored
  reads. No other capability needs it. What other EF packages need too is the check of the current
  transaction, so that is public in `Gloaming.EntityFrameworkCore`
  ([0049](0049-package-boundaries-without-friend-access.md#where-the-shared-code-is)).

## Consequences

- The guard can't detect a change without an entry, SQL or bulk writes. Consumers test that a change has its
  entry, and restrict the table with grants.
- No middleware, choice of changes, audit of refused attempts, evidence of tampering, retention or query
  service is supplied.

The [package README](../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md)
states the setup, errors and limits.
