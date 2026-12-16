# 0047: Shared staged participation

Date: 2026-12-10. Status: Implemented. Every adoption step is in effect: the architecture test
that limits `InternalsVisibleTo` to each package's own test assemblies
([0049](0049-package-boundaries-without-friend-access.md)), the Messaging pilot, in which due
intents, contributions and recurrence use the public API in
`Gloaming.EntityFrameworkCore.CapabilityAuthoring` ([pilot names](#pilot-2026-12-13-settled-names)),
Workflows on the same API, and audit, which verifies
its stored rows with the direct stored reads ([audit step](#audit-step-2026-12-13-direct-stored-reads)).
The outbox, the inbox and command receipts stage nothing: they write their rows with SQL on the
caller's transaction ([0050](0050-messaging-storage-seam.md)). Event-sourcing maintenance
adopted the API and then left it ([step 5](#step-5-2026-12-13-event-sourcing-maintenance)): its
rebuild saves its own repair. Command receipts adopted it too and then left it: under
[0050](0050-messaging-storage-seam.md) they insert on the caller's ADO.NET transaction and stage
nothing. The
[first 2026-12-12 amendment](#amendment-2026-12-12-one-gloaming-version-without-pins) removes the
exact-version friend dependencies and the friend-side release check. The
[second](#amendment-2026-12-12-public-extension-api-instead-of-friend-access) replaces the
internal module and its friend grants with a public extension API. The
[2026-12-13 amendment](#amendment-2026-12-13-natively-ended-transactions) makes every transaction
requirement, and the audit guard and the committed feed's callback guard through
`ParticipationTransactions.Current`, reject a native transaction committed, rolled back or
disposed underneath EF's wrapper. The
[2026-12-14 audit note](#note-2026-12-14-saved-audits-released-with-their-transaction) releases
saved audits once their transaction is no longer current.

## Context

Several capabilities stage rows in the caller's native EF transaction and leave saving and
commit to the caller. Their save guards accept a save only when the staged rows, the
_participants_, are the ones the operation proposed, in the same context lease and native
transaction. A _context lease_ is one use of a `DbContext` instance, identified by
`DbContext.ContextId`; a pooled instance receives a new lease each time it is rented. A
participant that EF already reports as `Unchanged` may be a genuine earlier save, premature
`AcceptAllChanges`, or a save undone by a savepoint rollback
([0008](0008-native-optimistic-aggregate-rebuilding.md)). Only its native stored values in the
original transaction tell these apart.

Six private implementations of this mechanism exist in five packages. Five attach evidence to
the `DbContext` instance and one attaches it to the staged row. Each repeats the lease check and
transaction pinning. All six verify `Unchanged` participants against stored values. Their
guarantees differ in ways no contract records.

| Implementation                                                                    | Association                                                           | Transaction checked at save                                                     | Failure latch                                      | `Unchanged` participants                                         | Value comparison                                                                                                            |
| --------------------------------------------------------------------------------- | --------------------------------------------------------------------- | ------------------------------------------------------------------------------- | -------------------------------------------------- | ---------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------- |
| `DueIntentScope` in `Gloaming.Messaging.EntityFrameworkCore.Postgres`             | Context lease: occurrence                                             | Pinned wrapper; connected, ReadCommitted, no ambient or enlisted transaction    | Operation and save failures                        | Stored values, sync and async                                    | Property comparer, structural JSON rejecting an undefined element, exact `DateTimeOffset`                                   |
| `ContributionScope` in the same package                                           | Context lease: set and contributions                                  | Same check, shared with due intents                                             | Operation and save failures                        | Stored values, sync and async                                    | As due intents, plus structural comparison of `jsonb` text                                                                  |
| `RecurrenceScope` in `Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres` | Context lease: generation row                                         | Same shape, from a private copy of the due-intent check                         | Operation and save failures                        | Stored values, sync and async                                    | CLR `Equals`                                                                                                                |
| `WorkflowChangeRegistry` in `Gloaming.Messaging.Workflows.EntityFrameworkCore`    | Context lease: process                                                | Wrapper identity only                                                           | None                                               | Stored values, sync and async                                    | Structural JSON, otherwise CLR `Equals`                                                                                     |
| `MaintenanceWriteRegistry` in `Gloaming.EventSourcing.EntityFrameworkCore`        | Context lease: one header/state pair, which must be the whole tracker | Wrapper identity only                                                           | One write per lease; no latch on failed validation | Stored values, sync and async                                    | Property comparer, structural JSON, exact `DateTimeOffset`                                                                  |
| `AuditStageRegistry` in `Gloaming.Auditing.EntityFrameworkCore`                   | Staged row, with its context lease                                    | Wrapper identity; connected                                                     | None                                               | Stored values for registered rows, sync and async                | Pending: exact JSON text. Stored: PostgreSQL microsecond timestamps and JSONB normalization                                 |

The differences that change a guarantee:

- Workflows and maintenance compare only the transaction wrapper at save, and audit
  also requires a connection. Any other shape check happens at staging, or not at all.
- Recurrence and, for non-JSON values, workflows compare with CLR `Equals`. This is
  exact for their current columns, but would drift from the others for a JSON or timestamp
  column.
- The row-keyed audit guard visits only rows the context still tracks. A staged audit row
  detached before saving is never verified, and its evidence lives as long as the row object;
  the context-keyed scopes reject a detached proposal.
- Recurrence carries a copy of the due-intent transaction check because
  `Gloaming.Messaging.EntityFrameworkCore.Postgres` grants it no internal access.

Related verifiers stay outside this decision. The committed feed's projection writes verify
rows after a save the feed itself owns, so no staged evidence crosses a caller's save. Tenant
ownership, event-stream append and event-reaction guards validate tracked state without
staged evidence and read nothing from the database. The outbox and inbox write their rows with
SQL on the caller's transaction at once, and due intents, contributions and workflows enqueue
their outgoing messages the same way, so no outbox or inbox row is staged
([0050](0050-messaging-storage-seam.md)). Event-sourcing maintenance no longer stages
evidence either: its rebuild saves its own repair inside the caller's transaction
([step 5](#step-5-2026-12-13-event-sourcing-maintenance)). The
Agents and Conversations EF stores (`EfChatHistoryProvider`, `EfCheckpointStore`,
`EfConversationTranscript`) save their own rows in the same call that stages them, inside the
caller's transaction when it has one, so they keep no staged evidence.

## Decision

One internal module in `Gloaming.EntityFrameworkCore` owns staged participation. Every
implementation above already references that package, directly or transitively. Each
capability keeps its proposal shape, its rules and its messages.

The decision has three parts that stand together:

- the module is internal, reached only through reviewed `InternalsVisibleTo` grants;
- the packages that hold an implementation above pin the exact version of
  `Gloaming.EntityFrameworkCore`;
- each of those friend packages runs its own release check before it first reaches the
  module ([Visibility](#visibility)); the two existing friend pairs carry the same pin and
  check for their own grantors.

The module owns:

- **Lease-bound association.** Per-context state is replaced when the context lease changes,
  so evidence never follows a pooled context instance into another lease.
- **Transaction pinning with a declared requirement.** The first staging operation pins the
  native transaction wrapper. Later staging and every save require the same wrapper and
  re-check the requirement.
- **A failure latch.** A failed staging operation or save-time verification marks the state
  failed until the lease is replaced. The caller rolls back, disposes and retries the whole
  operation with fresh state.
- **Value comparison.** Snapshots are cloned after change detection. Default equality uses the
  property's value comparer, structural JSON in which an undefined element never matches, and
  exact `DateTimeOffset`. A capability can override the comparison of individual properties;
  the override applies both to tracked values against the snapshot and to stored values
  against tracked values. It can also exclude generated values from the tracked comparison.
  Stored verification compares every property its read selects.
- **Stored verification.** Every `Unchanged` participant must match native stored values in
  the original transaction. Sync saves use native synchronous key reads; async saves use
  cancellable async reads. Reads happen only for `Unchanged` participants, which in a correct
  flow an earlier save in the same transaction wrote. A read finds the row by its key and, by
  default, selects every mapped column, so the saving role needs `SELECT` on all of them.

These checks stay at save time, not only at staging, because the caller owns the transaction
between the two. It can commit and begin another transaction, possibly at another isolation
level, or enter an ambient scope. EF can accept, or a savepoint can undo, an earlier save. Only
the lease, the pinned wrapper and stored values observed during the save tie a participant to
the transaction that commits.

Each capability keeps:

- the entity types it owns and its rule against writes that no proposal explains;
- its proposal record and allowed transitions, such as a revision advancing by one or the
  columns a lifecycle change may modify;
- its comparison overrides, such as structural `jsonb` text in contributions and audit's
  PostgreSQL normalization. Overrides that need relational metadata stay in the relational
  capability package;
- its exception messages and its public registration, through which the save coordinator runs
  its guard. The save coordinator is the capability's only save integration.

The interface is internal. The sketch shows signatures only; names settle in the pilot review:

```csharp
namespace Gloaming.EntityFrameworkCore;

internal enum ParticipationTransaction
{
    Pinned = 1, // the pinned wrapper, still connected
    Native = 2, // Pinned, with no ambient or enlisted System.Transactions transaction
    NativeReadCommitted = 3, // Native, at ReadCommitted isolation
}

// Returns null to use the default equality for this property.
internal delegate bool? PropertyComparison(IProperty property, object? actual, object? expected);

internal static class ParticipantValues
{
    // Compares tracked values with a snapshot.
    internal static bool Matches(
        EntityEntry entry,
        PropertyValues actual,
        PropertyValues expected,
        bool ignoreGenerated = false,
        PropertyComparison? comparison = null
    );
}

internal enum StoredRead
{
    AllColumns = 1,
    KeyAndGenerated = 2, // by key, generated columns only
}

internal sealed record StoredParticipant(
    EntityEntry Entry,
    PropertyComparison? Comparison = null,
    StoredRead Read = StoredRead.AllColumns
);

internal static class StoredParticipants
{
    internal static IDbContextTransaction RequireTransaction(
        DbContext database,
        ParticipationTransaction requirement
    );

    // Reads each row by key and compares every selected property with the entry's current
    // values. A missing row fails verification.
    internal static void Verify(IEnumerable<StoredParticipant> unchanged);

    internal static Task VerifyAsync(
        IEnumerable<StoredParticipant> unchanged,
        CancellationToken cancellationToken
    );
}

internal sealed class StagedParticipation<TProposal>(ParticipationTransaction requirement)
    where TProposal : class
{
    // Returns this lease's state, replacing state left by an earlier lease.
    internal ParticipationScope<TProposal> For(DbContext database);
}

internal sealed class ParticipationScope<TProposal>
    where TProposal : class
{
    internal IReadOnlyList<TProposal> Proposals { get; }

    // Checks the lease, latch and requirement; pins the wrapper on first use.
    internal IDbContextTransaction RequireTransaction();

    internal void Add(TProposal proposal);

    internal void Fail();

    // Detects changes; checks the latch, then the lease, pinned wrapper and requirement when
    // proposals exist; runs the capability's tracked rules; then verifies the returned
    // Unchanged participants against stored values. Any failure latches the scope.
    internal void Verify(Func<IReadOnlyList<TProposal>, IEnumerable<StoredParticipant>> inspect);

    internal Task VerifyAsync(
        Func<IReadOnlyList<TProposal>, IEnumerable<StoredParticipant>> inspect,
        CancellationToken cancellationToken
    );
}
```

Context-keyed capabilities use `StagedParticipation`. Row-keyed capabilities keep their row
association and use `StoredParticipants` and `ParticipantValues` directly. They have no
operation scope that could latch.

The module adds no dependency. Core EF exposes the native `DbTransaction` through
`IInfrastructure<DbTransaction>`, which the relational `GetDbTransaction` extension also uses,
and exposes enlistment through `ITransactionEnlistmentManager`. The pilot must show that each
requirement rejects exactly what the relational extension methods reject today.

### Visibility

`Gloaming.EntityFrameworkCore` grants `InternalsVisibleTo` to exactly the packages that hold an
implementation above, and to its coordinator test suite `EntityFrameworkCore.Tests`. Each friend
package declares a direct, exact-version dependency on `Gloaming.EntityFrameworkCore`, and the
architecture tests list every grant. Two friend packages that require different versions then
fail restore. A consumer who references an older `Gloaming.EntityFrameworkCore` directly fails
restore with `NU1605`, which the .NET SDK treats as an error by default. One who references a
newer version gets only NuGet's `NU1608` warning, and that combination is unsupported.

The runtime does not reject that combination. Every Gloaming assembly keeps `AssemblyVersion`
1.0.0.0 ([0033](0033-compatible-library-assembly-identities.md)), so a friend from one release
binds to the module from another without a load error. An internal member whose signature
changed fails at run time when the friend first reaches it, typically on the first staging
operation or save, with `MissingMethodException` or `TypeLoadException`. An internal member
whose behavior changed under the same signature fails silently: the friend runs the other
release's rules, and a save guard can accept what its own release would reject.

Accepting that risk on the strength of `NU1608` is not chosen, because the silent case defeats
the guarantee the module exists to keep. Each friend package therefore carries a release
check. Before it first reaches its grantor's internals, it compares its own
`AssemblyInformationalVersion`, without build metadata, with the grantor's, read through the
grantor's public metadata. When they differ it throws `InvalidOperationException` naming both
versions. The check runs from code that references no internal member, so a mismatched
install fails with that message before it stages or verifies anything. It identifies
releases, not builds: builds of unreleased commits all carry the last release's version, so
mixing them passes the check.

The check is deliberately duplicated in each friend package, a few lines each. A shared copy
would live in the grantor, so a friend would run the other release's check, which is the
binding this check exists to refuse.

Friend access already carries the internal telemetry mechanism from `Gloaming.Messaging` to its
PostgreSQL package ([0012](0012-durable-diagnostic-context-and-native-telemetry.md)). This
decision grants the same access from `Gloaming.EntityFrameworkCore`, and requires exact-version
dependencies and the friend-side release check for every friend pair, including the two
existing ones.

A public seam is not chosen. No consumer has shown a need for it
([library design conventions](../conventions/library-design.md)). The types would publish EF
tracking objects (`EntityEntry`, `PropertyValues`) as supported contract, and a public type is
harder to withdraw than an internal one. A consumer could also record evidence that a save
guard then accepts: the reusable permit framework that
[0008](0008-native-optimistic-aggregate-rebuilding.md) excludes. The internal module is not
one: only the capability that owns a proposal records it, consumers can neither create nor
present evidence, and every check can only reject a save. If a consumer-owned capability needs
the same guarantees, a later decision can publish a minimal seam over this module.

### Pilot

The pilot is the Messaging family's due intents, contributions and recurrence. Their scopes
are structurally parallel, share one transaction requirement (`NativeReadCommitted`), and span
two packages. The pilot also removes the copied transaction check and adds direct references
from `Gloaming.Messaging.EntityFrameworkCore.Postgres` and
`Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres` to `Gloaming.EntityFrameworkCore`.
No behavior changes: recurrence gains the default comparison rules, which are exact for its
current columns.

Its proofs:

- connection-free lease replacement, latch and comparison cases in the coordinator suite
  `EntityFrameworkCore.Tests`;
- in each pilot package's suite, its release check rejecting a differing grantor version, and
  running on every entry path before the package's first internal call;
- the existing PostgreSQL contracts in the due-intent, contribution and recurrence suites
  (premature acceptance, savepoint rollback, repeated saves, native async reads), passing
  without edits to their assertions;
- one contract that each of those suites runs for its own capability: a pooled context reused in
  another lease, a save in the same lease under a replaced transaction with no earlier
  failure, and a failed operation followed by a save in the same transaction;
- mutations in the module that remove the lease reset, the pin, the latch or the stored read.
  Each must fail at least one contract test for each of the three capabilities, in a case only
  that capability's participants can fail. The existing recurrence premature-acceptance and
  savepoint cases also stage a due intent, so they pass even when recurrence's own participant
  is not verified. For the stored read, recurrence's isolating case is the `progress` fault.
  New recurrence cases for the other mutations must fault only the recurrence participant or
  stage no finite occurrence.

If the pilot needs capability hooks beyond a proposal, a tracked-rule callback, a generated-value
filter and a property comparison override, the module is not deep enough. In that case, stop and
keep the per-family implementations, and record their differences in each contract instead.

### Adoption order

Each step is one reviewable change. The family's existing suites pass, and the change notes
name any tightened guarantee.

1. Before the pilot, friend-coupled packages carry exact-version dependencies and their own
   release checks, and the architecture tests list every friend grant. That includes the two
   existing pairs: `Gloaming.Messaging` to `Gloaming.Messaging.EntityFrameworkCore.Postgres`,
   and `Gloaming.Persistence.EntityFrameworkCore` to its PostgreSQL package.
2. Messaging due intents, contributions and recurrence: the pilot.
3. Command receipts: none. They adopted the API (`NativeReadCommitted`) and left it when
   [0050](0050-messaging-storage-seam.md) moved them to the caller's ADO.NET transaction, where
   `RetainAsync` inserts at once and no staged proposal crosses a caller's save.
4. Workflows (`Native`). Staging and save also require a connected transaction, save re-checks
   the ambient and enlisted rules that staging already applies, and failures latch.
5. Event-sourcing maintenance: none. The rebuild saves its own repair inside the caller's
   transaction, so no staged proposal crosses a caller's save
   ([step 5](#step-5-2026-12-13-event-sourcing-maintenance)).
6. Audit (`Pinned`): no transaction change. Its stored verification moves onto the shared
   reads, with its PostgreSQL normalization as a comparison override. It keeps its exact-text
   pending check and its row association.

## Consequences

`Gloaming.EntityFrameworkCore` gains friend grants to six packages and one test suite, and
the six packages pin its exact version and check its release. Gloaming's NuGet packages
release as one train, so packages from one release always share a version and pass both. A
newer consumer override, which NuGet only warns about, fails at the release check before
anything is staged, instead of binding silently across releases under the fixed
`AssemblyVersion` ([0033](0033-compatible-library-assembly-identities.md)). The check costs
one metadata comparison per friend assembly, at first use.

[0008](0008-native-optimistic-aggregate-rebuilding.md) keeps no maintenance association: its
rebuild saves its own repair ([step 5](#step-5-2026-12-13-event-sourcing-maintenance)). No
public bypass or permit framework is introduced.

This amends [0044](0044-json-admission-package.md), which allows a mechanism shared between
packages only in a focused public package or as deliberate duplication. An internal module
reached through reviewed friend access with exact-version dependencies and a release check is
a third form.

A fix to lease, transaction, latch or stored-verification rules lands once. Capability rules,
proposal shapes and messages remain local. Raw SQL, bulk writes, omitted staging and omitted
guards remain outside every capability's contract.

## Amendment 2026-12-12: one Gloaming version without pins

Friend packages declare ordinary minimum-version dependencies on their grantors and carry no
release check. This removes:

- the second and third parts of the [Decision](#decision): the exact-version dependencies and
  the friend-side release checks, including those the two existing friend pairs carry for their
  own grantors;
- the exact-version dependency and the release check from [Visibility](#visibility), and the
  release-check proof from the [Pilot](#pilot);
- both from adoption step 1, which now requires only that the architecture tests list every
  friend grant, including the two existing pairs;
- the pin and the check from the Consequences, including from this record's amendment of
  [0044](0044-json-admission-package.md): the third sharing form is an internal module reached
  through reviewed friend access.

The internal module, its reviewed `InternalsVisibleTo` grants and the architecture tests that
fix which packages may read which internals stay.

An application instead uses one version for every Gloaming package, and mixed versions are
unsupported ([one Gloaming version](../compatibility.md#one-gloaming-version)). The binding
that Visibility describes stays possible: a friend from one release runs beside its grantor
from another under the fixed `AssemblyVersion`, and can fail with `MissingMethodException` or
`TypeLoadException`, or run the other release's rules. Gloaming does not detect that install.
Consumers keep their Gloaming packages aligned, for example with one Dependabot group or one
version variable.

Exact pins refuse only some mixed installs. A newer direct grantor reference raises only
NuGet's `NU1608` warning, so the pin needed the release check, with its per-friend code and
proofs, to close the gap. Comparable .NET package families, such as Microsoft Agent Framework,
EF Core and OpenTelemetry, declare minimum-version sibling dependencies and leave alignment to
the consumer. Npgsql's EF Core provider adds only a major-version upper bound on EF Core, and
of the families compared only xUnit v3 pins its own packages exactly. One rule for every
Gloaming package, kept by the consumer's version management, was chosen over a pin and a check
for each friend pair.

## Amendment 2026-12-12: public extension API instead of friend access

[0049](0049-package-boundaries-without-friend-access.md) limits `InternalsVisibleTo` to each
package's own test assemblies. The staged-participation module is therefore a public extension
API in `Gloaming.EntityFrameworkCore`, not an internal module reached through friend access.
This replaces:

- the [Decision](#decision)'s opening sentence and its first part: the module is public, in a
  namespace of its own named for capability authors, and documented for them. It is reached
  through ordinary references, not reviewed grants. "No public interface changes" now means
  that no capability's public interface changes;
- "The interface is internal" and the `internal` modifiers in the interface sketch. The types
  and members become public; their names and the namespace settle in the pilot review;
- [Visibility](#visibility): `Gloaming.EntityFrameworkCore` may grant `InternalsVisibleTo` only
  to its own test suite, `EntityFrameworkCore.Tests`, and the six packages reference it with
  ordinary minimum-version dependencies. Its paragraph against a public seam no longer applies;
- adoption step 1, which is now 0049's architecture test;
- the friend grants in the Consequences; and its amendment of [0044](0044-json-admission-package.md).
  The module takes 0049's first form: public API in the lowest package that owns the concept;
- the first amendment's statement that the internal module and its reviewed grants stay.

The public documentation states what a capability author takes on: the lease association, the
transaction requirements, the latch, the default comparison and its overrides, and the stored
reads with the `SELECT` they need. Making the module public does not add the permit framework
that [0008](0008-native-optimistic-aggregate-rebuilding.md) excludes. Each capability keeps its
`StagedParticipation` instance private, so other code can add no proposal to it and present no
evidence its guard accepts. Code that builds its own instance affects only the saves its own
guard checks, and every check can only reject a save. The API exposes EF's tracking types
`EntityEntry` and `PropertyValues`, which are part of EF's public API rather than its
`.Internal` namespaces.

The pilot, its proofs, its stop condition, the adoption order from step 2 on, and each
capability's proposals, rules and messages stay as decided. The pilot also
documents the public API and shows its public API difference.

## Pilot 2026-12-13: settled names

The pilot settles the public API in `Gloaming.EntityFrameworkCore.CapabilityAuthoring`, documented
in the [package README](../../src/Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors):
`StagedParticipation<TProposal>`, `ParticipationScope<TProposal>`, `ParticipationTransaction`,
`PropertyComparison`, `ParticipantValues` and `StoredParticipant`. It differs from the sketch in
these ways:

- `ParticipantValues.Matches(actual, expected, comparison)` takes no entry, and
  `MatchesExceptGenerated` replaces the `ignoreGenerated` flag.
- `StagedParticipation` takes the capability's name with its requirement. The scope's own
  failures (a failed or replaced lease, a replaced transaction, an unmet requirement and a
  stored mismatch) name it in their messages; each capability keeps the messages of its own
  rules. A failed `RequireTransaction` latches the state, as the capabilities' operations already
  did.
- `StoredParticipants` and `StoredRead` are not public yet. The row-keyed
  [audit step](#audit-step-2026-12-13-direct-stored-reads) adds the direct stored reads, and
  [`StoredRead`](#storedread-key-and-generated-reads) adds the narrower read.

The pilot needs no hook beyond a proposal, a tracked-rule callback, a generated-value filter and a
property comparison override. Due intents use the override for their payload, which is jsonb text
that PostgreSQL normalizes on storage, and keep no stored check of their own.

The recurrence `progress` fault named in the [Pilot](#pilot) proofs is rejected by recurrence's
tracked snapshot check before any stored read, so it doesn't isolate the stored read. The pilot's
isolating stored-read case for each capability stages only that capability's row and marks it
`Unchanged` before any save.

## Step 5 2026-12-13: event-sourcing maintenance

Event-sourcing maintenance adopted the API with the `Pinned` requirement, then left it. Staging
was the only reason maintenance needed a lease, a transaction pin, a failure latch and stored
reads: `RebuildAsync` staged a header and state replacement and returned, and any code could run
before the caller saved. `RebuildAsync` now saves its own repair inside the caller's transaction,
which the caller still commits ([0008](0008-native-optimistic-aggregate-rebuilding.md)). The
event-stream save guard accepts inline state that changes without appended events only while
that save runs, and only when the context tracks nothing but the rebuild's header and state. It
reads nothing from the database, and nothing latches. `Gloaming.EventSourcing.EntityFrameworkCore`
no longer uses `Gloaming.EntityFrameworkCore.CapabilityAuthoring`.

## Audit step 2026-12-13: direct stored reads

Adoption step 6 adds `StoredParticipants` to `Gloaming.EntityFrameworkCore.CapabilityAuthoring`
for row-keyed capabilities. It differs from the sketch in these ways:

- `Verify(name, unchanged)` and `VerifyAsync(name, unchanged, cancellationToken)` take the
  capability's name, which the stored-mismatch message carries, as `StagedParticipation` does.
  They reject a participant that isn't `Unchanged` with `ArgumentException` before any read. They
  check no transaction and hold no state, so nothing latches. `ParticipationScope` runs the same
  reads.
- `StoredParticipants.RequireTransaction` isn't added. Audit's `Pinned` rule is unchanged and stays
  in the capability with its messages: staging needs a current transaction that still has its
  connection, and a save needs each staged row's registration to name the saving lease and the
  same connected wrapper. The
  [2026-12-13 amendment](#amendment-2026-12-13-natively-ended-transactions) replaces the
  connection check with `ParticipationTransactions.Current` at `Pinned`.
- `StoredRead` isn't added either; [`StoredRead`](#storedread-key-and-generated-reads) adds it
  with the narrower read.

Audit keeps its row association, its exact-text pending check and its check of an `Unchanged`
row's tracked values against the staged envelope. Its stored check moves onto the shared reads: it
compares every stored property with the tracked value instead of the stored envelope with the
staged entry. Its PostgreSQL normalization is a comparison override for `DateTimeOffset`
properties: they compare by instant, as `OccurredAt` did, and under Npgsql they accept the tracked
value at PostgreSQL's microsecond precision. The default comparison already ignores the member
order JSONB stores. Two public failures change:

- A column the consumer maps onto `AuditRecord` beyond the envelope, such as a shadow property
  added through the `ConfigureAudit` builder, must also read back as tracked. A stored value that
  differs now rejects the save, including one the database stores differently from the tracked
  value, such as a rounded `numeric` or padded `char(n)`. A value the database generates at
  insert reads back as tracked.
- A missing or mismatched stored row fails with the module's message, `An unchanged audit
  participant must already match stored values in the original transaction.`

### Note 2026-12-14: saved audits released with their transaction

While the EF transaction that staged an audit is current, the audit guard keeps everything
above: the association, the exact-text pending
check, the tracked-envelope check and the stored read. Once that transaction is no longer current,
a later save, in another transaction or with none, neither reads nor rejects the saved `Unchanged`
audit. Until this note such a save rejected with `Save audits in the active native transaction
that staged them.`, so a context that had saved an audit couldn't run another operation. Gloaming
0.3.0 skipped every `Unchanged` audit; the rejection arrived with the stored check added after
that release.

The guard tells transactions apart by EF's transaction object. A staged
audit that no save reached stays bound, and a wrapper whose native transaction ended underneath it
still rejects through `ParticipationTransactions.Current`. The guard keeps its own
condition rather than a shared helper: the rule is one reference comparison against
`DatabaseFacade.CurrentTransaction`.

## StoredRead: key-and-generated reads

`StoredRead` is public in `Gloaming.EntityFrameworkCore.CapabilityAuthoring`, with a third
`StoredParticipant` parameter, `Read`, which defaults to `StoredRead.AllColumns`. It differs
from the sketch in these ways:

- `StoredRead.KeyAndGenerated` finds the row by key and selects the key and every scalar property
  EF marks as generated (any `ValueGenerated` other than `Never`), and compares only those. Like
  EF's own `GetDatabaseValues`, the read is untracked and ignores query filters; it is built from
  EF's public provider-extension expressions, with no reflection over generic methods.
- The stored reads reject an undefined `Read` before any read: the direct reads with
  `ArgumentException`, a scope's `Verify` with its message for an invalid participant.
- `StoredParticipants.RequireTransaction` still isn't added.

No Gloaming capability uses `KeyAndGenerated`. The outbox and inbox stage nothing: enqueue and
intake insert with SQL on the caller's transaction ([0050](0050-messaging-storage-seam.md)), and
due intents, contributions and workflows enqueue their outgoing messages the same way, so their
scopes hold only their own rows.

Due intents need no stored check of their own: their payload is jsonb text, so the provider reads
every retained occurrence, and a suppression stages a tracked change that the shared stored reads
verify once it is saved.

## Amendment 2026-12-13: natively ended transactions

EF's transaction wrapper stays current when the caller commits, rolls back or disposes the native
transaction underneath it, for example through `GetDbTransaction().Commit()`. The requirement
checked only that the native transaction still returned a connection. With Npgsql 10 that held
only after the connection closed: a committed or rolled-back `NpgsqlTransaction` keeps its
connection, and a disposed one throws `ObjectDisposedException` from `Connection`.

Every `ParticipationTransaction` requirement now needs an active native transaction: one whose
`DbTransaction.IsolationLevel` and `Connection` both return, with a connection. A provider's
`InvalidOperationException` from either member, which includes `ObjectDisposedException`, marks
the transaction as ended. The check uses only these two public ADO.NET members; it has no
provider-specific code or reflection. Npgsql 10 refuses the isolation level of a committed,
rolled-back or closed transaction, and both members of a disposed one.

The amendment adds `ParticipationTransactions.Current(database, requirement)` to
`Gloaming.EntityFrameworkCore.CapabilityAuthoring`. It returns the context's current transaction
when it meets the requirement and `null` otherwise; it pins and latches nothing and issues no
command. `ParticipationScope.RequireTransaction` runs it, and the row-keyed audit guard
replaces its own `Connection` check with it at `Pinned`, keeping its association and messages.
The [audit step](#audit-step-2026-12-13-direct-stored-reads) kept that rule in the
capability with its messages; the shared check leaves the messages there and gives every
adopter one rule.

The committed feed's callback guard runs it at `Pinned` too. After a projection callback, the
guard checks that the turn's own transaction is still current on the feed's connection; it used
the same `Connection` check. `Gloaming.EventSourcing.EntityFrameworkCore.Postgres` therefore
references `Gloaming.EntityFrameworkCore`. The feed stages no evidence, so the rest of this
decision still doesn't apply to it.

What the check can't detect:

- A provider that keeps returning both members after its transaction ends passes the check, and
  its first command fails instead.
- Npgsql derives a native transaction's completion from its connection's transaction status and
  reuses the object, even a disposed one, for the next transaction begun natively on that
  connection. Once the connection is in a transaction again, the object passes as the original.
  EF refuses to begin a transaction while its wrapper is current, so only native code reaches
  this.

Public failures that change, under a native transaction committed, rolled back or disposed
underneath EF's wrapper:

- Due intents, contributions, recurrence and Workflows reject an
  acquisition, staging operation or save with the capability's requirement message,
  `Use the original active native ... for {name} operations.`, before any command. The
  `NativeReadCommitted` capabilities used to fail with Npgsql's `This NpgsqlTransaction has
  completed; it is no longer usable.` after a commit or rollback, which already latched; the
  `Native` and `Pinned` ones failed at their first command with `Transaction is already
  completed`. A save their own guard rejects now latches the lease for those too.
- `IAudit.Stage` rejects with `Audit staging requires an active native EF transaction.`; an
  audit save rejects with `Save audits in the active native transaction that staged them.` They
  used to accept a committed
  or rolled-back transaction, whose first command then failed with `Transaction is already
  completed`. These guards latch nothing.
- Where any of these used to throw `ObjectDisposedException` for a disposed native transaction,
  they throw their `InvalidOperationException` instead.
- A committed-feed projection turn whose callback commits, rolls back or disposes the native
  transaction fails with `The callback replaced or completed the owning transaction.` before the
  turn's save. It used to fail at its next command with `Transaction is already completed`, or
  with `ObjectDisposedException` from the guard after disposal. The status stays `Failed`.
- A save runs its guards in registration or override order, so the first guard to run names the
  failure.
