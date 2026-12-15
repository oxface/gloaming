# Native EF event stores and aggregate rebuilding

The package references the package-free EventSourcing core, Events.History integrity checks,
Gloaming.Json payload admission, Gloaming.EntityFrameworkCore, EF Core Relational and DI
abstractions. It does not reference a database provider, tenancy, business Contracts or an
event codec. PostgreSQL is the verified runtime; other relational providers are not certified.

For [shared save composition](../../Gloaming.EntityFrameworkCore/README.md), required-inline-state
configuration declares the event-streams requirement. Register AddEventStreamValidation<TContext>()
and install ConfigureGloamingCapabilities<TContext>(provider) in native scoped options. The existing
validator runs after preparation. Explicit overrides described below remain an alternative; do not
install both recipes for the same validation. Store, reducer and native transaction contracts are unchanged.

## Model and save boundary

Implement IEventStreamRecord on the header, including its application-managed Guid
ConcurrencyStamp. Use the supplied StoredEventRecord or your own IStoredEventRecord envelope.
ConfigureEventSourcingStorage<TStreamRecord,TStoredEventRecord>() maps headers, envelopes, the complete
PK/FK, unique per-stream positions and native Version/ConcurrencyStamp concurrency tokens.
An overload accepts native composite key expressions for tenant-owned rows. Configure payload
as JSONB in your PostgreSQL consumer. JsonElement is the durable envelope payload, not the
shape of a domain event: heterogeneous concrete event types serialize into separate envelopes.
The library admits and clones payloads before tracking (see [payload admission](#payload-admission));
consumers select aliases, schemas and decoding.

Map one IInlineStateRecord row per complete stream key, its Version as a native concurrency
token, and its RecordedAt. The row's primary key is its foreign key to the complete stream primary
key; you choose those property names, and the library fills them from the header through the
native model. ConfigureRequiredInlineState<TStreamRecord,TStoredEventRecord,TInlineStateRecord>(streamType)
registers the required aggregate. Each inline-state row type serves one registration per model;
map a separate row type for each stream family. The registration is three string annotations on
the inline-state entity type: Gloaming:RequiredInlineStateFamily holds streamType, and
Gloaming:RequiredInlineStateStream and Gloaming:RequiredInlineStateEvents hold the stream and event
entity type names. Migration snapshots and designers include them; they change no schema, so a
model difference in them alone produces an empty migration. Call ValidateEventStreamChanges() in
**both** native SaveChanges(bool) and SaveChangesAsync(bool,CancellationToken) overrides before
calling base.
It validates complete event/state/header metadata participation before SQL and admits each
inserted event payload (see [payload admission](#payload-admission)). An omitted append
timestamp must already match its proposed stored value; this conditional native read preserves
valid equal-time appends. Body semantics remain consumer-owned outside the maintenance proposal.
It does not install itself
or protect raw SQL, bulk updates, external writers or consumers which omit the save guard.
For maintenance, modified header/state entries must preserve their complete observed original
values so native column selection cannot omit reconstructed state. Unchanged entries must already
have their complete reconstructed values stored in the original transaction. Premature acceptance and a saved repair undone by
savepoint rollback are rejected. Healthy already-stored inline state and valid repeated saves
remain supported. These native primary-key reads ignore EF query filters; database permissions
and RLS still apply. The explicit guard performs synchronous reads even in an async save override.
The registered capability and regeneration executor instead use cancellable async reads on their
async paths. Native JSON values are compared structurally; UTC timestamp offsets remain exact.
DbSet properties and context markers are unnecessary; native Set<T>() and Entry(instance) work.
Use ordinary independent single-table rows with mapped unconverted CLR keys.

## Writing

Derive a typed module store from EventStore<TAggregate,TEvent,TStreamRecord,TStoredEventRecord>,
which implements the core's `IEventStore<TAggregate>`; application code can depend on that
interface without referencing this package.
Its constructor passes the module's concrete DbContext, EventRecordMapping and TimeProvider.
ConfigureInlineState(new AggregateStateMappingImplementation()) binds that aggregate's state.
CreateStream supplies ownership and consumer-specific fields; the library assigns identity,
stream type, event positions, GUIDs, UTC batch time, version and concurrency stamp.
The state mapping converts row to aggregate and aggregate to a fresh detached row. The library
fills its complete key/version/time. It preserves EF's original header and state tokens.

~~~csharp
await using var transaction = await database.Database.BeginTransactionAsync(token);
var aggregate = await store.GetForWritingAsync(id, expectedVersion, token);
aggregate ??= StockPositionAggregate.Create(openRequest);
aggregate.Receive(receipts);
await store.AppendAsync(aggregate, token);
await database.SaveChangesAsync(token);
await transaction.CommitAsync(token);
~~~

GetForWritingAsync captures a filtered header and matching inline state. Missing streams return
null; existing required state must exactly match the head and recorded time. No automatic
catch-up or replay happens on this path. Eligibility, reducers, accepted events and business
validation stay in the aggregate/consumer. AppendAsync encodes the entire batch and state before
changing tracked rows, then advances the header and adds envelopes with the updated aggregate.
One append per observation/context is supported. Empty/rejected decisions need no append.
Final SaveChanges, commit/rollback and error classification are consumer-owned.

### Writer clocks

Each append takes one UTC batch time from the store's TimeProvider (`TimeProvider.System`
unless the consumer registers another) and records it on the events, the header UpdatedAt and
any required inline state. Appending to an existing stream throws InvalidOperationException
("Recorded UTC time cannot regress.") when that time is earlier than the observed header's
UpdatedAt. Equal times are accepted. The library does not clamp, reorder or retry the time.

Every process and replica that appends to the same stream must therefore use synchronized UTC
clocks. With skew, a writer whose clock trails the stream's last append fails until its own
clock passes that time. A backward clock step makes that host's appends to recently written
streams fail for the size of the step. The exception is not DbUpdateConcurrencyException, so a
retry policy that only retries concurrency conflicts treats it as permanent.

Keep writers on a disciplined time source that slews rather than steps the clock, and monitor
clock offset. Treat this exception as a deployment fault, not a business rejection. To recover,
dispose the transaction, context and aggregate, then reload and decide again once the writer's
clock has passed the stream's UpdatedAt, or run the command on a writer with a synchronized
clock. Fix the clock before retrying in a loop. Do not edit stored UpdatedAt or RecordedAt
values to unblock writes: history readers validate retained times as ordered metadata.

Raw streams omit required state and override LoadAggregateAsync with their existing captured
history loading path. They can use the provided bounded history reader described below.
This package does not provide a projection engine.
InlineStateReader<TStreamRecord,TInlineStateRecord>.ReadAsync supports filtered state lookup; Validate checks an
already fetched row without another query. Consumers build Queries/Filters with native LINQ,
including mapped predicates and joins. Read queries never repair stored state.

Inline and history readers bind complete mapped key values as SQL parameters, as in native
captured-variable predicates. This lets EF reuse a query shape as key values change. Both
readers retain native query filters and no-tracking behavior.

## Bounded event history

EventHistoryReader<TEvent,TStreamRecord,TStoredEventRecord> implements
IEventHistoryReader<TEvent,TStreamRecord>. Derive a module reader and pass its concrete DbContext
and expected stream type to the constructor. Implement DecodeEvent(record) using your event
codec or direct JSON. TEvent may be an interface spanning heterogeneous concrete event payloads;
TStoredEventRecord is their common persistence envelope. No decoder adapter or mandatory codec
package is required. Native scoped DI can alias the concrete reader through the interface.

~~~csharp
var events = await historyReader.ReadAsync(observedStream, cancellationToken: token);
var earlier = await historyReader.ReadAsync(observedStream, throughVersion: 2, cancellationToken: token);
~~~

The caller selects the stream first. ReadAsync never reloads it: the default bound is its
observed version, and an explicit bound must be between 1 and that version. Selection uses the
complete native PK/FK, including ownership components; native query filters remain active.
Ordering and the upper bound execute in SQL. Missing first/middle/tail positions, time regression,
non-UTC metadata and inconsistent stream endpoints fail before any payload is decoded. An earlier
prefix validates its creation endpoint and selected metadata, not excluded history.
An explicit version may fall inside an append batch and reconstruct intermediate state that was
never served as a committed inline aggregate. Recorded timestamps are not unique batch identities.

Results retain each event's version and recorded time. The reader tracks/saves nothing and
requires no transaction for ordinary reads. Missing streams, recorded-time cutoff selection,
tenant admission and live-view evolution remain consumer policy. Rebuilding uses the same scoped
module context and its explicit transaction. A later committed append is excluded from an already
observed prefix; only a fresh stream observation discovers it.

Argument errors and unsupported native mappings propagate as native argument/operation exceptions.
Range gaps/order/time regression use EventHistoryException from Events.History. Invalid stream,
UTC or endpoint metadata uses InvalidDataException. Decoder/EF/provider faults and cancellation
propagate. There is no retry, streaming/page limit, global ordering, catch-up or repair in the
reader. Payload upcasting can be supplied in the consumer's decoder through optional
[Events.Serialization](../../Gloaming.Events/Gloaming.Events.Serialization/README.md);
it adds no dependency or automatic repair to this package.
The entire selected prefix is materialized; no capacity/performance guarantee is made.

## Encoding and EF tracking

AggregateStateMapping explicitly restores a domain aggregate from its persistence record and
encodes its evolved state into a fresh detached record. EventRecordMapping encodes each concrete
event into its envelope. These mappings keep domain construction, payload codecs and consumer
ownership fields explicit. They do not create objects through inferred constructors.

The domain aggregate and tracked EF state record are separate objects. Command decisions evolve
the aggregate first. The library validates all event/state encodings before tracking anything,
then attaches the observed record to preserve its original concurrency values and copies the
encoded values into it. Missing state is added instead. No save or commit happens in this step.
JsonElement.Clone gives an envelope payload an independent JSON document lifetime; it does not
control EF tracking or make JSON mutable. One append per loaded aggregate is supported: pending
facts remain on the aggregate, so a second append through the same observation is rejected even
after SaveChanges. Discard the context and aggregate after rollback or faults.

## Payload admission

Each event payload supports at most 64 nested JSON containers and at most 1 MiB (1,048,576
bytes) of canonical JSON, only numbers and strings PostgreSQL JSONB can store, and no object
that repeats a property name, which JSONB would collapse to its last value: the same rule as
[message payloads](../../Gloaming.Messaging/Gloaming.Messaging/README.md#payload-admission),
applied through [Gloaming.Json](../../Gloaming.Json/README.md#admission-rule).
Canonical size is the UTF-8 length of the text PostgreSQL renders from the stored JSONB value,
so numbers count in full positional notation and input whitespace does not count.
`AppendAsync` rejects a violation with `JsonException` while it encodes the batch, before
anything is tracked, even when the mapping's serializer or parser allowed more. The limits are
fixed constants, not options.

The [save guard](#model-and-save-boundary), called explicitly or registered as the
`event-streams` capability, admits again every inserted row of an envelope type that
ConfigureRequiredInlineState registers. That covers a row staged directly through EF and a
payload replaced on the tracked row after `AppendAsync`. A violation throws `JsonException`,
and a JSON `null` or undefined payload throws InvalidOperationException, before EF sends any
write command. Each payload `AppendAsync` encoded is therefore admitted twice. A change to an
already saved event row fails the guard's append-only check.

The bound keeps every admitted payload readable by the
[committed feed](../Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md#explicit-reads-and-turns).
It covers the payload only. Other envelope columns, stored rows read by history, rebuild or
regeneration, and rows that bypass both `AppendAsync` and the guard are not checked: an EF save
in a context without the guard, an envelope type that no required inline state registers (which
raw streams can use), other sessions and native SQL. Consumers still bound
their own collection sizes and decoder limits. See [ADR 0042](../../../docs/adr/0042-event-payload-admission.md),
[ADR 0044](../../../docs/adr/0044-json-admission-package.md) and
[ADR 0048](../../../docs/adr/0048-envelope-payload-admission.md).

## Executable examples

- Aggregate writes: [StockPositionCommands](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionCommands.cs)
  shows load/create, state-dependent decisions and append; [StockIssueJourney](../../../samples/Wholesale/IntegrationTests/Scenarios/EventPersistence/StockIssueJourney.cs)
  supplies explicit transactions, save/commit and rollback.
- Required inline aggregate: [StockPositionStateMapping](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionStateMapping.cs)
  converts domain/persistence state; [StockPositionQueries](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionQueries.cs)
  filters and joins that stored state with native EF. This is the single required aggregate,
  not an additional persisted read projection. Additional inline views remain deferred.
- Explicit rebuild: [StockPositionRebuilder](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionRebuilder.cs)
  delegates history loading and evolution; [RebuildJourney](../../../samples/Wholesale/IntegrationTests/Scenarios/EventPersistence/RebuildJourney.cs)
  registers maintenance independently and executes replay, save/commit and a subsequent command.
- Minimal consumer without tenant or codec setup: [Ledger consumer](../tests/EventSourcingPostgres.IntegrationTests/RebuildConsumer.cs)
  and [executable rebuild tests](../tests/EventSourcingPostgres.IntegrationTests/RebuildTests.cs).

Run the canonical [Wholesale product](../../../samples/Wholesale/README.md) through its API and
[Worker module operations](../../../samples/Wholesale/Worker/README.md#module-operations). The retained
[test-owned scenarios](../../../samples/Wholesale/IntegrationTests/Scenarios/EventPersistence/README.md)
exercise the same consumer-owned completion boundary as the snippets above.

## Independent maintenance

Derive AggregateRebuilder<TAggregate,TEvent,TStreamRecord,TInlineStateRecord>, which implements
the core's `IAggregateRebuilder<TAggregate>`, supplying the typed context,
stream type, state mapping and IEventHistoryReader<TEvent,TStreamRecord>. Implement Rehydrate using
effect-free historical evolution, without producing pending events or re-running eligibility.
The rebuilder requests the complete observed prefix from the reader and validates the result
with EventHistoryReader's own prefix rules, so an independently implemented reader meets the
same range, UTC and endpoint checks and fails with the same exceptions. It does not inject
IEventStore: that interface owns writing, and maintenance can be registered without command
writing. StockPositionRebuilder passes its existing module reader directly to the base constructor.

~~~csharp
await using var transaction = await database.Database.BeginTransactionAsync(token);
var result = await rebuilder.RebuildAsync(id, token);
await database.SaveChangesAsync(token);
await transaction.CommitAsync(token);
~~~

Use a fresh context for one terminal rebuild. It returns null for a missing filtered stream.
It validates prefix length/order/UTC endpoints and reconstructed identity/version/no pending
facts, then inserts missing state or copies encoded values into the observed row. It can repair
an unreadable body without decoding it. Persistent ahead state rejects repair. If a fresh header
read verifies that an append advanced the head/stamp to cover the observed state, the stale
capture instead raises a native concurrency exception. Healthy state need not be
rewritten. Repair preserves facts, event version and recorded times, changing only the header's
technical stamp. A private exact write association lets the native save guard accept this
state replacement; it is not a public bypass or maintenance scheduling framework.
The association is a private instance of the
[staged-participation API](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors)
with the `Pinned` requirement. `RebuildAsync` requires the context's current transaction, whose
native `DbTransaction` is still active, pins that wrapper for the context lease and requires it
again before staging. Every save after a staged repair in that lease requires the same pinned,
still active wrapper. A native transaction committed, rolled back or disposed under EF's wrapper,
or whose connection was closed, is rejected with the maintenance message before any command; the
API's [transaction requirement](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors)
names what it detects.
An `Unchanged` tracking state alone is not evidence that the repair participated in saving.
After `SaveChanges(false)`, accept the successfully saved changes before another save, as native
EF requires for retaining the original optimistic tokens until acceptance. Do not accept a
proposal that has not been saved; discard failed contexts and replay from fresh state. Once
`RebuildAsync` has checked its arguments and cancellation token, any failure latches the context
lease, as does a rejected or cancelled maintenance save: every later save in that lease fails
with "Dispose failed event-sourcing maintenance operation state before recovery.", including an
ordinary append and a save after the fault was removed, and every later `RebuildAsync` in it
fails with "Dispose failed or replaced event-sourcing maintenance operation state.". A rebuild
that returns null stages nothing and doesn't latch, but its transaction stays pinned for the
lease: a later `RebuildAsync` in another transaction of that context fails with "Save
event-sourcing maintenance proposals in their original native transaction." and latches. Rebuild
each transaction's streams in its own context.

Every append and repair generates a new stamp. A stale writer can decide from pre-repair state,
but its native header UPDATE loses after repair commits. An append can likewise invalidate an
already captured rebuild. Two repairs compete through the same token. This is optimistic online
maintenance: operations can overlap and fail at save; they do not block before loading. Repair
cannot undo a bad command already committed before capture. Consumers may add operational
exclusion, retries from fresh loads or maintenance windows as their policy requires.

## Complete regeneration operations

`AggregateRegenerator<TAggregate,TContext>` is an optional executor over the provided rebuilder.
Calling it delegates one complete maintenance operation, including its native transaction,
save/commit and cleanup. Direct `IAggregateRebuilder<TAggregate>` calls above remain staging
operations whose caller saves/commits. Ordinary stores and reads never invoke regeneration.
There is no new package, provider dependency, scheduler or hosted service.

Register the native typed context and existing `AddAggregateRebuilder<TAggregate,TRebuilder>()`.
The executor can be constructed directly or registered using native DI; its only constructor
dependency is `IServiceScopeFactory`. Each attempt creates a new scope, resolves the selected
`TContext` and rebuilder and begins a native read-committed transaction. Successful replay must
have the existing private maintenance association in that exact context/transaction for the
requested ID; an unrelated rebuilder/context pairing fails before save.

```csharp
var executor = new AggregateRegenerator<Ledger, LedgerDatabase>(scopes);
var result = await executor.RegenerateAsync(
    id,
    new AggregateRegenerationOptions
    {
        MaxAttempts = 3,
        RetryDelay = TimeSpan.FromMilliseconds(100),
    },
    progress: progress, // IProgress<AggregateRegenerationProgress>, or omit progress entirely
    cancellationToken: token);
```

The [independent direct-JSON ledger proofs](../tests/EventSourcingPostgres.IntegrationTests/RegenerationTests.cs)
exercise this public executor without Wholesale, tenancy or serialization packages. The
[stock-position adoption](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionMaintenance.cs)
supplies a consumer-owned native scope-factory decorator that publishes its already-authorized
immutable tenant before returning each scope. Initialize required context before resolving the
attempt's DbContext; complete asynchronous admission before invoking the executor. A factory
must dispose a created scope if initialization fails before returning it. Inventory resolves
only synchronous context-establishment services before that return. Initialization failure
returns Failed without Started progress and counts as one attempt. Consumers needing no
operation context use the ordinary native scope factory. Context establishment grants no authority.

Options default to one attempt and zero delay. MaxAttempts must be positive; RetryDelay is a
constant nonnegative interval within native Task.Delay's supported range. Invalid arguments
throw before an attempt. Cancellation before the first attempt returns Cancelled with zero
attempts. Other operational failures are returned after cleanup. Ambient transactions and
nonfresh contexts are rejected; there is no adoption of another operation's transaction.

| Result status | Meaning |
| --- | --- |
| Completed | Commit acknowledged. CapturedHead identifies the repaired head at that commit. |
| NotFound | No stream within the consumer's native filter. |
| Conflict | Recognized contention exhausted the selected attempt budget. |
| Cancelled | Cancellation before entering commit; work/context discarded. |
| Failed | Other pre-commit failure, including integrity, scope creation, synchronous Report or SQL errors. |
| Indeterminate | Commit was attempted but acknowledgment failed/cancelled; no automatic retry. |

The result carries Attempts, optional CapturedHead and diagnostic Error. CapturedHead alone
never establishes durability. Cleanup errors remain available in Error without replacing an
acknowledged Completed status; inspect Error even after completion if cleanup diagnostics matter.
The executor attempts both transaction and scope disposal. Failed cleanup prevents automatic retry.
It does not log exception messages; the consumer chooses safe presentation and exit codes.

The optional native `IProgress<AggregateRegenerationProgress>` receives Report calls in order:
Started after initialized scope creation, Replayed after staging/association validation, and
Retrying after disposing a failed attempt. Values carry attempt, optional captured metadata
and optional diagnostic error. Notification delivery belongs to the reporter: standard
`Progress<T>` posts through its captured SynchronizationContext or the thread pool, so handlers
may run after completion and their errors are outside the returned outcome. A synchronous
Report failure before commit stops the operation. Terminal outcomes are returned, with no
Report calls after acknowledged commit. Later notification delivery/cancellation cannot change
that known outcome. See [native progress dispatch](https://learn.microsoft.com/en-us/dotnet/api/system.progress-1#remarks).

The CLI supplies an inline `IProgress<T>` implementation to flush ordered JSON. UI consumers can
choose standard `Progress<T>`; they must not treat delivered progress as a commit ledger or
assume notifications are drained when the operation task completes.

Only verified stale captures and native save concurrency entries belonging to that attempt's
exact maintenance association permit retry. The ahead-state check re-reads the filtered header
and requires a valid advanced version/new stamp, the same complete key/creation metadata and a
head covering the observed state. An arbitrary InvalidDataException, unrelated concurrency
entry or SQL constraint is not contention. Two repairs inserting the same missing state may
produce a provider-specific unique violation before a header conflict; that remains Failed.
Dispose/restart explicitly after correcting an error or inspecting an indeterminate outcome.

Replay must be deterministic and free of external effects. Explicit restart replays the full
current prefix and may change the technical stamp again. Full history remains materialized in
memory; synchronous consumer evolution is uninterrupted. Cancellation is checked at IO/stage
boundaries, with no large-stream performance or mid-evolution latency guarantee. Continuous
writes can exhaust retries. Admission, retry values, logs, reducer rollout, any pause/drain
window and scheduling remain consumer-owned. Bad retained facts and previously committed bad
business decisions are not repaired by regenerating derived state.

The [operator guide](../../../samples/Wholesale/Worker/Maintenance/stock-regeneration.md) demonstrates finite regeneration with explicit admission and execution options.

## Registration, errors and recovery

AddEventStore<TAggregate,TStore>() registers writing only. AddAggregateRebuilder<TAggregate,
TRebuilder>() registers maintenance only. AddEventStore<TAggregate,TStore,TRebuilder>() composes
both. Each role is scoped and aliases its concrete implementation through ordinary TryAdd DI
semantics; repeated registration keeps existing bindings. Native overrides remain possible.
The writing helper supplies TimeProvider.System if absent. Separate role constructors choose
explicit typed contexts, so a common scope never resolves an ambiguous bare DbContext. Writing
requires no history registration; maintenance requires no writer registration.

Malformed caller input and envelope metadata use native argument errors. Unsupported models,
missing/replaced transactions, invalid observations, empty or repeated append and clock regression
use InvalidOperationException; see [writer clocks](#writer-clocks) for the synchronized-clock
obligation. Invalid persisted state and history metadata use InvalidDataException; history
range gaps/order, missing or extra trailing positions and time regression use
EventHistoryException; an
advanced state observed between reads and expected-version mismatch use DbUpdateConcurrencyException.
SQL conflicts use native EF/provider errors, including possible per-stream position/creation
constraint failures before the header UPDATE. Codec errors, overflow and cancellation propagate.
Do not classify unrelated constraints as stream conflicts. Equal UTC recorded times are allowed.

Dispose the whole transaction/context and aggregate after faults or rollback; reload and decide
again. Direct store/rebuilder calls have no automatic retry or completion; the optional executor
above supplies bounded maintenance execution only. There is no tracker rollback, concurrent
context use, automatic ambiguous-commit reconciliation or fencing of uncooperative writers.
Complete key/tenant admission remains consumer-owned. PostgreSQL tests exercise actual native
SQL, rollback and fresh recovery.

See [capabilities and supported limits](../docs/capabilities.md),
[aggregate core](../Gloaming.EventSourcing/README.md),
[standalone adoption](../samples/EventStorageDemo/README.md) and
[tenant-owned composition](../../../samples/Wholesale/IntegrationTests/Scenarios/EventPersistence/README.md).
