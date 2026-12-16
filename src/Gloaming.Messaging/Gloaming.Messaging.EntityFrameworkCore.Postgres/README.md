# PostgreSQL due intents and contribution sets

Finite due-time handoff and technical contribution sets for EF Core messaging on PostgreSQL.
References the Messaging EF adapter, `Gloaming.EntityFrameworkCore` and native Npgsql EF. No
RabbitMQ/Rebus transport or business contract dependency. PostgreSQL is explicit: an incompatible
model fails when an operation is constructed or resolved, before any I/O.

Outbox and inbox storage is not in this package. It is the EF-free
[Gloaming.Messaging.Postgres](../Gloaming.Messaging.Postgres/README.md), whose outbox these
operations enqueue through.

Optional [finite due-time intents](../docs/due-intents.md) retain occurrences and perform
bounded atomic handoff to the module's outbox with explicit Stage/Suppress/Release operations.
Source policy, clock, native transaction/save/commit and worker composition remain
consumer-owned. Select `ConfigurePostgresDueIntents` and its save validation separately. The
occurrence record accepts no EF query filters; restrict its rows with PostgreSQL RLS.

Optional [technical contribution sets](../docs/contributions.md) retain named content and one
completion/timeout notice with consumer-selected participant/count policy. Select their own
mapping/save guards; no workflow runner, recurrence package or business approval model is required.

## Outbox handoff

Release, contribution outcomes and released timeouts insert their envelopes through the
module's `IOutbox<TContext>`, at once on the context's current transaction
(`database.Database.CurrentTransaction!.GetDbTransaction()`) and before the caller's save. The
outbox table must therefore be in the same database. Pass the outbox to each operation:

```csharp
var outbox = new PostgresOutbox<PersonnelDatabase>(new StorageTable("personnel", "outgoing"));
var intents = new PostgresDueIntents<PersonnelDatabase>(database, outbox);
var sets = new PostgresContributionSets<PersonnelDatabase>(database, outbox);
```

`AddPostgresDueIntents<TContext>()` and `AddPostgresContributions<TContext>()` register the
operations as scoped services that resolve `IOutbox<TContext>`, so register the outbox as well,
for example with `AddPostgresOutbox<TContext>(table)` from `Gloaming.Messaging.Postgres`. The
EF model doesn't map the outbox, and the operations don't check that its table exists: a missing
table fails at the first insert. Commit only after the save succeeds; otherwise the messages
commit without the staged changes. The outbox's contract, DDL and grants are in
[its package](../Gloaming.Messaging.Postgres/README.md).

## Provided tables

Every table this package and the recurrence package provide keeps what its `Configure*` method
maps. Constructing an operation, or resolving a registered one, applies the
[provided-table mapping check](../Gloaming.Messaging.EntityFrameworkCore/README.md#provided-table-mapping-check)
to it, once per model and without opening a connection.

Occurrence, contribution and recurrence records reject query filters, and the contribution and
recurrence operations also require unfiltered occurrence records. Restrict their rows with
PostgreSQL row-level security instead.

## Identifiers

`ConfigurePostgresDueIntents` and `ConfigurePostgresContributions` use their schema and table
names as quoted PostgreSQL identifiers. Each name must be nonblank, contain no NUL, `{` or `}`
character and have at most 63 UTF-8 bytes, because PostgreSQL truncates a longer identifier and
the operations' native SQL reads a brace as a format item. The mapping
rejects any other name with an `ArgumentException` for that parameter. The outbox table follows
its own package's [identifier rule](../Gloaming.Messaging.Postgres/README.md#identifiers).

## Payload budget

Envelopes admit at most 1 MiB of canonical JSON: the UTF-8 length of the payload's PostgreSQL
JSONB text rendering, in which every number appears in full positional form. See
[payload admission](../Gloaming.Messaging/README.md#payload-admission). Contribution values
follow the same rule. Due-intent staging and contribution registration receive payloads
admitted before any SQL runs, so this package writes only payloads within the budget. Due-intent
release and contribution additions and timeouts admit an envelope again when they rebuild it
from a row. That check rejects a row another writer stored beyond the budget only after
PostgreSQL has rendered it and the caller has read it in full, so it does not bound the read.

## Observability

Release logs a warning for an occurrence whose envelope cannot be rebuilt, through the context's
logger factory and with its schedule and occurrence IDs only. See
[durable message observability](../docs/observability.md) for the signals of the outbox
dispatch that follows the handoff.
