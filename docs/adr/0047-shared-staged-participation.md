# 0047: Shared staged participation

Date: 2026-12-10. Status: Implemented.

## Context

Some capabilities stage rows in the caller's native EF transaction and leave saving and commit
to the caller. Their save guards accept a save only when the staged rows, the _participants_,
are the ones the operation proposed, in the same context lease and native transaction. A
_context lease_ is one use of a `DbContext` instance, identified by `DbContext.ContextId`; a
pooled instance receives a new lease each time it is rented.

The checks must run at save time, not only at staging, because the caller owns the transaction
between the two. It can commit and begin another transaction, possibly at another isolation
level, or enter an ambient scope. EF can accept an earlier save prematurely, or a savepoint can
undo one. A participant that EF reports as `Unchanged` may therefore be a genuine earlier save,
premature `AcceptAllChanges` or a save that a savepoint rollback undid. Only its native stored
values in the original transaction tell these apart.

Every staging capability needs the same four mechanics: a lease check, a transaction pin, a
failure latch and stored verification. Implemented separately per capability, they drift: one
checks only the transaction wrapper at save while another also checks isolation and ambient
transactions, one compares values with CLR `Equals` while another compares JSON structurally,
and a package that cannot read a sibling's code copies it.

## Decision

One public extension API for capability authors owns those mechanics:
`Gloaming.EntityFrameworkCore.CapabilityAuthoring` in `Gloaming.EntityFrameworkCore`, documented
in [its README](../../src/Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors).
Every capability that stages through it already references that package for its save
coordinator registration. The API guarantees:

- **Lease-bound association.** `StagedParticipation<TProposal>.For` returns the state of the
  context's current lease and replaces the state an earlier lease left, so evidence never
  follows a pooled instance into another lease.
- **A transaction requirement and pin.** `ParticipationTransaction` is `Pinned`, `Native` (no
  ambient or enlisted transaction) or `NativeReadCommitted` (also ReadCommitted isolation). The
  first transaction check pins the current transaction wrapper; that is normally the first
  staging operation, but a verification that reads `Unchanged` participants before any staging
  also pins. Later staging requires the same wrapper and re-checks the requirement. A save
  verification does so when the lease has proposals or when the capability's rules return
  `Unchanged` participants to read. A verification with neither runs the rules without a
  transaction check, even after a pin, so a save that touches none of the capability's rows
  needs no transaction; the next staging operation still checks the pin.
- **A failure latch.** A failed staging operation, requirement check, capability rule or stored
  read fails the lease's state. Every later staging operation and save verification in that
  lease is rejected; the caller rolls back, disposes the context and retries the whole
  operation.
- **Value comparison.** `ParticipantValues` compares JSON structurally (an undefined element
  never matches), `DateTimeOffset` by instant and offset, and other values with the property's
  value comparer. An `IPropertyComparison` override decides individual properties, and
  `MatchesExceptGenerated` skips values the database generates.
- **Stored verification.** Every `Unchanged` participant must match its native stored row in
  the original transaction: synchronous reads for synchronous saves, cancellable asynchronous
  reads for asynchronous ones. A read finds the row by key and by default selects every mapped
  column (`StoredRead.AllColumns`), so the saving role needs `SELECT` on all of them.
  `StoredRead.KeyAndGenerated` selects only the key and generated columns. A missing row fails.
  Like EF's `GetDatabaseValues`, the read is untracked and ignores the model's query filters;
  database grants and row security still apply.

Every requirement needs an _active_ native transaction: one whose `DbTransaction.IsolationLevel`
and `Connection` both return, with a connection. EF's wrapper stays current when the caller
commits, rolls back or disposes the native transaction underneath it, or its connection closes.
A provider's `InvalidOperationException` (including `ObjectDisposedException`) from either
member, or a missing connection, marks the transaction as ended. The check uses only these two
public ADO.NET members and issues no command; it has no provider-specific code or reflection.

The API has two shapes:

- **Context-keyed:** `StagedParticipation` and `ParticipationScope` hold a lease's proposals,
  pin and latch, so the pin and latch above belong to this shape. The capability gives its
  tracked rules, an `IParticipationRules<TProposal>`, to its `StagedParticipation` once, and its
  guard calls `Verify` or `VerifyAsync`, which run them on the saving context; the rules return
  the `Unchanged` participants to read, and the verification reads and compares them. No Gloaming
  capability has this shape since Workflows lost its save guard
  ([0014](0014-bounded-durable-continuations.md)). Audit is the API's only user left, and it uses
  the transaction check alone.
- **Row-keyed:** a capability that keeps its evidence with each staged row keeps that
  association, its own transaction rule and its messages. It checks the transaction with
  `ParticipationTransactions.Current(database, requirement)`, which pins and latches nothing, and
  verifies its `Unchanged` participants with `StoredParticipants.Verify` or `VerifyAsync`. No
  Gloaming capability has this shape since [audit](#audit) stopped comparing stored values.

Each capability keeps the entity types it owns and its rule against writes no proposal
explains; its proposal record and allowed transitions; its comparison overrides, which stay in
the relational package when they need relational metadata; its exception messages; and its
public registration, through which the save coordinator runs its guard. The save coordinator
is the capability's only save integration.

| Capability | Package | Shape | Requirement |
| --- | --- | --- | --- |
| Audit | `Gloaming.Auditing.EntityFrameworkCore` | `ParticipationTransactions.Current` at staging, and [its own guard](#audit) | `Pinned` |

Microsoft.Data.Sqlite reports a ReadCommitted transaction as Serializable, so
`NativeReadCommitted` rejects every SQLite transaction. No Gloaming capability requires it today.

Other guards stay outside this API because nothing they accept crosses a caller's save as
staged evidence:

- the outbox, the inbox, due intents, contribution sets, recurrence and command receipts write their
  rows with SQL on the caller's transaction at once, and workflows write their outgoing messages the
  same way ([0050](0050-messaging-storage-seam.md));
- aggregate rebuilding saves its own repair inside the caller's transaction
  ([0005](0005-aggregate-writes-and-rebuilding.md));
- tenant ownership validates tracked state only and reads nothing from the database;
- event-reaction dispatch runs in the save it belongs to: the save coordinator's prepare phase
  dispatches the events the registered sources and the operation sink hold at that save, which
  need not be tracked entities, and requires a current EF transaction only when events are
  pending. It runs before change detection, so its reactions' writes join that save, and
  nothing it accepts is carried to a later save as evidence. With automatic detection off the
  save coordinator detects nothing, so a reaction that edits a tracked entity detects that edit
  itself;
- the agent and conversation stores save their own rows in the call that stages them
  ([0031](0031-native-agent-persistence.md)). The namespace also holds `PartitionedRecords`,
  their shared append-only partition rule.

### Audit

The audit guard refuses exactly two things:

- a tracked audit that is modified or deleted;
- an unsaved audit when the active transaction is not the one that staged it.

It reads tracked state only and never queries the database. Each staged row holds a reference to
the EF transaction that staged it, and the guard compares that reference with
`ParticipationTransactions.Current`, so a transaction that ended underneath EF's wrapper counts as
ended. It doesn't check a saved audit, so a context that saved one can run another operation.

The event store registers no save guard, because one would protect only against the consumer's own
code ([0034](0034-durable-json-admission.md)). The same is true of the first refusal. Audit keeps
it because it is what an audit trail promises: application code does not quietly edit it through
EF.

The second refusal protects against more than the consumer's own code in its own transaction. The
trigger can be a lost database session: EF's retry runs the operation again on the same context,
which still tracks the audit of the failed attempt. The write lands in another transaction, or in
none. Without the refusal the retry commits two audits for one change, and a context that is used
again after a rollback stores an audit whose change was never saved. That breaks the promise that an
entry commits or rolls back with its change.

The guard doesn't check that an added audit came from `Stage` or still equals the staged entry. Only
the consumer's own code in its own transaction could cause either.

Rejected: reading saved audits back before each later save, to notice that a savepoint rollback
undid one or that EF accepted one without saving it (a premature `AcceptAllChanges`). Both are the
consumer's own code in its own transaction. The read needs a `SELECT` grant that a role which only
writes audits doesn't have, and it costs one query per saved audit per later save. Comparing the
stored columns as well would turn a legal column type, such as `datetimeoffset(3)` or a rounded
`numeric`, into a failure of every later save in the transaction.

### Why the API is public

The API is public because shipped packages grant `InternalsVisibleTo` only to their own tests
([0049](0049-package-boundaries-without-friend-access.md)), and the mechanism is a real contract
between `Gloaming.EntityFrameworkCore` and the capability packages. It exposes EF's public
tracking types `EntityEntry` and `PropertyValues`, not EF's `.Internal` namespaces. The capability
packages reference `Gloaming.EntityFrameworkCore` with ordinary minimum-version dependencies;
an application keeps every Gloaming package on one version
([one Gloaming version](../compatibility.md#one-gloaming-version)).

Publishing the API adds no permit framework, which [0005](0005-aggregate-writes-and-rebuilding.md)
excludes. Each capability keeps its `StagedParticipation` instance private, so other code can add
no proposal to it and present no evidence its guard accepts. Code that builds its own instance
affects only the saves its own guard checks, and every check can only reject a save.

### Rejected alternatives

- **A private implementation per capability.** Guarantees drift, and a fix to a lease,
  transaction, latch or stored-read rule must land in each package.
- **An internal module reached through `InternalsVisibleTo` grants.** It hides a contract and
  binds a friend from one release to its grantor from another under the fixed `AssemblyVersion`
  ([0033](0033-compatible-library-assembly-identities.md)); 0049 rejects friend access.
- **Exact-version pins with a friend-side release check.** Pins refuse only some mixed
  installs: a newer direct reference to the grantor raises only NuGet's `NU1608` warning, so each
  friend would also need its own release check, code and proofs. Comparable .NET families,
  such as Microsoft Agent Framework, EF Core and OpenTelemetry, declare minimum-version sibling
  dependencies and leave alignment to the consumer.
- **Verification only at staging.** The caller owns the transaction between staging and save.

## Consequences

A fix to the lease, transaction, latch or stored-read rules lands once; proposal shapes,
capability rules and messages stay local. The API is public surface of
`Gloaming.EntityFrameworkCore`, so changing it is a public, versioned change.

The default stored read needs `SELECT` on every mapped column of a participant's table. No
Gloaming capability uses `StoredRead.KeyAndGenerated`.

What the transaction check cannot detect:

- A provider that keeps returning both members after its transaction ends passes the check, and
  its first command fails instead.
- Npgsql derives a native transaction's completion from its connection's transaction status and
  reuses the object, even a disposed one, for the next transaction begun natively on that
  connection. Once the connection is in a transaction again, the object passes as the original.
  EF refuses to begin a transaction while its wrapper is current, so only native code reaches
  this.

Raw SQL, bulk writes, omitted staging and omitted guards remain outside every capability's contract.
The connection-free rules are proven in `EntityFrameworkCore.Tests`, and the Auditing suite proves
the transaction check against natively committed, rolled-back and disposed Npgsql transactions.
