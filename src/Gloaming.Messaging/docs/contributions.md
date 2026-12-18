# Technical contribution sets

The PostgreSQL messaging package supplies an explicit bounded named-contribution protocol.
It retains immutable expected identities, a consumer-selected required distinct count and original
completion/timeout envelopes. The selected count is technical readiness; participants, quorum
meaning, authorization, business approval and current-generation relevance remain consumer-owned.
No workflow graph, worker, clock, transaction, schema migration, save or commit is installed.

## Setup and native ownership

Import `Gloaming.Messaging.EntityFrameworkCore.Postgres`. Configure the two independent mapped
capabilities in the owning context and register the module's outbox from
[Gloaming.Messaging.Postgres](../Gloaming.Messaging.Postgres/README.md). The outbox operation does
not consult EF mappings; the module's migration creates the table from that package's DDL:

```csharp
modelBuilder.ConfigurePostgresDueIntents("work");
modelBuilder.ConfigurePostgresContributions("work");

services.AddPostgresOutbox<WorkDatabase>(WorkDatabase.Outbox);
services.AddPostgresContributions<WorkDatabase>();
options.ConfigureGloamingCapabilities<WorkDatabase>(serviceProvider);
```

The save coordinator comes from `Gloaming.EntityFrameworkCore`. The registration also adds the
finite-intent guard, and the save coordinator runs them on both native save paths; the
registered operations resolve `IOutbox<WorkDatabase>`. Completion and
timeout notices are inserted through that outbox at once on the context's transaction, before the
save; commit only after the save succeeds. The constructor reads the table names and query
filters from the native model without opening a connection; a missing mapping or a query filter
fails before operation I/O. The outbox table's existence is not checked.

Consumer migrations deploy `contribution_sets` and `contributions` before writers start. Schema
and table names are configurable and follow the package's
[identifier rule](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#identifiers); column names/types
and complete keys are fixed. Set identity is ordinal `(ScopeKey, WorkId, GenerationId)`. Content
adds ordinal ContributorId to that key and has a restrictive complete-key foreign key to its set.
Scope/contributor IDs are nonblank, at most 256 .NET characters and cannot rely on case folding.
Contributor IDs cannot contain NUL. Scope is independent of optional envelope TenantKey.

Expected identities/count and full retained terminal templates are versioned JSONB represented
as strings by the provided record. Native registration validates their JSONB representation before
contributions accumulate. A positive bigint Revision is the set concurrency token; State uses
explicit integer values 1..3. Content is immutable name/positive schema/JSONB payload. Keep the
[provided tables](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#provided-tables),
with no query filters on them or the occurrences. DueAt, when present, is UTC timestamp precision 6. Required
guards reject direct edits/deletes; explicit maintenance/removal requires separate authority.

Use a fresh owning context and original explicit native PostgreSQL ReadCommitted transaction
for each decision. Use each complete set generation once in that context; business rows and other
generations may participate. The caller saves and commits all proposals. The model also requires
the finite table, and the database the outbox table, when a particular definition selects no
timeout.

## Register and contribute

```csharp
var key = new ContributionSetKey(scope, workId, generationId);
var definition = new ContributionSetDefinition(
    expected: ["alpha", "beta", "gamma"],
    required: 2,
    completion: originalReadyNotice,
    timeout: null);

await using var transaction = await database.Database.BeginTransactionAsync(token);
new PostgresContributionSets<WorkDatabase>(database, outbox).Register(key, definition);
await database.SaveChangesAsync(token);
await transaction.CommitAsync(token);
```

Register performs no I/O. It freezes 1..100 distinct expected identities and required count 1..N.
Selecting N requires all selected identities. Other counts are explicitly chosen by consumers;
weighted votes, mandatory subgroups, permission/admission, participant discovery, approval and
consolidation are not inferred. Original full completion notice is retained, including schema,
JSON payload and diagnostics. Use globally unused delivery IDs within the module outbox lifetime.
A retained complete generation cannot be reused. A business action receipt is separate when an
uncertain registration must recover its original key/result.

A later fresh transaction calls `AddAsync(key, contributorId, new ContributionValue(name,
schemaVersion, payload), token)`, then saves/commits. The operation locks the generation until
commit, reads at most 101 retained contributions, and admits only an explicit expected identity.
The contribution admits its non-null JSON with the
[message payload rule](../Gloaming.Messaging/README.md#payload-admission): at most 64 nested
containers, only values JSONB can store, no repeated property names and no number whose
positional form is more than 32 characters longer than written. A violation fails with
`JsonException` before staging, and so does a value whose JSON text is longer than 1 MiB
(1,048,576 bytes) of UTF-8, counted as given
([size budget](../../Gloaming.Json/README.md#size-budget)); registration applies the same size
check to the completion and timeout notices. The completing addition and the timeout enqueue
their notice without the whitespace PostgreSQL adds when it renders the retained envelope; an
outbox that refuses it as longer than its budget fails that call. The timeout signal is a
[due intent](due-intents.md): an outbox that refuses it at release leaves it Pending. Each later
addition,
including an equal
retry, reads up to 101 retained values under the generation lock and admits each again, without
the size check. The size check bounds the text written, not the text PostgreSQL renders when
the values are read back, which separators and numbers in exponent notation, at most 32
characters longer each, can make larger. A
value another writer stored outside the rule is rendered in full before that readback admission
rejects it,
and every later addition to the generation then fails with `InvalidDataException`, with the
admission `JsonException` as its inner exception; an eligible timeout reads no values and still
closes it. Retained terminal-envelope wrappers accommodate the same
payload depth. Source document disposal cannot change it. Equal
identity/name/schema/JSON-value repeat returns Duplicate without another notice. Different complete
content throws `ContributionConflictException`, including after terminal closure. Original wire
content remains the comparison basis; business upcasting/normalization is a consumer decision.
Object order and numeric lexical formatting do not distinguish equal JSON values; array order does.

Producer payloads and terminal templates have unique object property names recursively, including
objects inside arrays and escaped-equivalent names. JSONB discards earlier duplicates; admission
rejects that ambiguous shape when the value or envelope is constructed, which keeps equal retries
and native saved-evidence checks coherent. Payload schemas remain opaque; the protocol does not
interpret fields or select a serializer/reader. Consumers still bound raw input sizes.

A new identity below the selected count returns Accepted. Reaching it stages Completed plus the
original outbox notice in the same transaction. Already retained content remains readable. A new
unrecorded expected identity after closure returns AlreadyCompleted/AlreadyTimedOut and is not
retained. Equal retained duplicates still return Duplicate. These results are proposals until commit;
technical completion is not business success or external acceptance.

## Optional timeout and races

Select `ContributionTimeout(dueAtUtc, originalSignal, originalTimeoutOutcome)` explicitly in the
definition. Completion, signal and timeout-outcome delivery IDs must be distinct. Register stages
the original signal through finite intents with key `(ScopeKey, WorkId, GenerationId)`; this key
is reserved for that generation's timeout. Release/publishing/intake are separately selected roles.
The signal's receiver validates trusted origin and consumer relevance before invoking timeout.

`TimeoutAsync(key, observedAtUtc, token)` locks the same generation. Before retained due time it
returns NotDue. An eligible open set stages TimedOut plus its original outcome. Repeat closure
returns AlreadyTimedOut/AlreadyCompleted without another notice. A definition without timeout
rejects this operation. There is no ambient clock; use explicit UTC microsecond instants.

Completion or timeout also suppresses the pending finite signal in the same save/commit. An
already released signal cannot be recalled; its receiver must recheck terminal/current relevance.
Missing timeout evidence fails rather than claiming successful suppression. Cancellation of a
finite signal alone does not close or cancel its contribution set.

Last arrival and eligible timeout have one generation-lock winner. Arrival does not read a clock:
it can win after the nominal due instant if timeout has not closed work. This is not strict business
deadline enforcement, FIFO or fairness. Consumers enforce their own deadline/admission rules and
keep source-row/head lock acquisition order consistent. A due timer is an invitation to reconsider
current state. Registering another generation does not deactivate old business relevance; consumers
lock/update their own current-generation row and reject stale input/outcomes.

## Save, recovery and deployment

Required guards retain exact original/current proposal snapshots for set and contribution
participants, plus finite suppression. Omitted/detached/mutated/prematurely accepted participants or
changed EF original values reject before SQL. Unchanged proposals require matching native stored
values in the original transaction, including after savepoint rollback. Successful true saves and
false saves followed by native AcceptAllChanges support repeated validation. Native failure,
cancellation, conflict or validation failure requires disposal and fresh recovery. The guards use
the shared [staged-participation contract](../../Gloaming.EntityFrameworkCore/README.md#staged-participation-for-capability-authors).
Their stored reads select every mapped set and contribution column, so a role that
saves again in the same transaction needs `SELECT` on those columns. A pooled context starts
each lease with fresh state.

Add and timeout rebuild the generation's retained definition, including its terminal templates,
under the lock. A definition that direct SQL left outside these rules fails both operations with
`InvalidDataException`, with any decoder or constructor error as its inner exception, before
anything is staged. Unlike unreadable inbox, outbox and due-intent envelopes
([ADR 0027](../../../docs/adr/0027-technical-contribution-completion.md)),
no operation closes, dead-letters or skips such a generation. Its timeout signal stays pending and
is released as usual, and the receiver's timeout fails the same way, so the receiving inbox's
failure policy retries or dead-letters that delivery. While the signal is still pending,
`PostgresDueIntents<TContext>.SuppressAsync` with the finite key `(ScopeKey, WorkId, GenerationId)`
suppresses it without reading the definition; after release it returns AlreadyReleased. The
consumer then moves its current-generation row to a new generation. The set row remains retained,
and repairing or removing it is consumer SQL with maintenance authority.
Add also reads and rebuilds every retained contribution of the generation, and one that the
provider cannot decode or that is outside these rules fails it the same way. Timeout reads no
contributions, so it still closes such a generation when due.

A lost commit response may already mean success. Fresh equal contribution/timeout attempts read
retained state and preserve original notice identity. Do not reuse the failed context or blindly
replay an old proposal. Outbox publication still has its documented acceptance uncertainty and
receivers need retained intake/business idempotency. No exactly-once external effect follows.

Runtime credentials need schema USAGE, set SELECT/INSERT/UPDATE, content SELECT/INSERT, finite
SELECT/INSERT/UPDATE and outbox SELECT/INSERT. No content UPDATE/DELETE, set DELETE, schema CREATE
or outbox completion authority is required. These are privileged module operations, not tenant
admission or an RLS claim. SELECT covers retained payloads/templates; authorize inspection separately.

Deploy consumer-owned tables/grants and compatible readers before selected writers. Retain set,
contribution and finite identity evidence for the module lifetime; removal ends duplicate/content/
generation protection and can permit old work again. No automatic pruning or expiry of evidence
is supplied. This is one provided format. Before 1.0, a release may change its schema/protocol
without reading contribution rows stored by an earlier Gloaming version. Existing finite/outbox
consumers remain independent.

Contribution business state and its readers remain application-owned. Provider tests cover
consumer-selected counts, native races, rollback, response loss, participant suppression and
retained JSON.
