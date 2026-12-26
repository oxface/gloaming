# Ordered visible entries

`EfConversationTranscript<TContext>` retains append-only envelopes in the consumer's native
EF context. This .NET 11 EF Relational package has no agent framework or model vendor;
its Gloaming dependencies are the [save coordinator](../../Gloaming.EntityFrameworkCore/README.md)
and [Gloaming.Json](../../Gloaming.Json/README.md#size-budget) for the payload's size budget.

```csharp
modelBuilder.ConfigureConversationTranscript("documents");

// Registers the context and its factory. Scoped: the factory's contexts then get the same
// operation's services, and so the same partition, as the injected context.
services.AddDbContextFactory<DocumentsDbContext>(
    options => options.UseNpgsql(connection), ServiceLifetime.Scoped);
// Registers the partitioned-records guard once for this context and installs the save coordinator:
services.AddPartitionedRecordsSaveGuard<DocumentsDbContext>(db => db.AdmittedPartitionKey);

// db is the injected DocumentsDbContext, contexts the injected IDbContextFactory<DocumentsDbContext>.
var transcript = new EfConversationTranscript<DocumentsDbContext>(
    db, contexts, partition, conversation);
// Existing caller transaction and serialized conversation write already established.
var entry = await transcript.AppendAsync(entryId, "document.proposed", 2,
    JsonSerializer.SerializeToElement(typedProposal, consumerJson), occurredAt, token);
var page = await transcript.ReadAsync(afterSequence: 0, maxCount: 100, cancellationToken: token);
```

`db` and `contexts` must admit the same partition. With the default singleton lifetime, a
context that takes a scoped service fails to be created from the factory when scope validation is on;
otherwise it can admit another partition, and the guard then rejects the write with "The record
belongs to another partition." The transcript refuses a pooled factory
(`AddPooledDbContextFactory`), because a pool would hand the caller's connection to the context's
next user.

The caller supplies a nonempty stable entry ID, nonblank type up to 100 characters, positive
schema version, defined JSON payload and occurrence time. The transcript stores and returns the
occurrence time converted to UTC (offset zero), so any offset is accepted. Serialization and
projection use native consumer adapters; the library imposes no DTO family, renderer,
action/version whitelist or localization. Payload text preserves the supplied JSON, of at most
1 MiB (1,048,576 bytes) of UTF-8 unless the store is given another budget:

```csharp
var transcript = new EfConversationTranscript<DocumentsDbContext>(
    db, contexts, partition, conversation, maxPayloadBytes: 256 * 1024);
```

`AppendAsync` refuses a larger payload with `JsonException`, from `JsonAdmission.AdmitSize`, before it
queries or saves anything. The budget is the only `Gloaming.Json` check it calls. The store itself
refuses invalid UTF-8, also with `JsonException`; other limits of the admission rule, such as nesting,
are the consumer's to check with `JsonAdmission.Admit`. Reads don't measure, so lowering the budget
leaves retained entries readable.

The module owns disclosure, authorship, accepted-business audit selection, schema/migrations and
SELECT/INSERT-only runtime grants.
Model/tool context is not automatically copied to visible entries.

Reads are oldest-first by sequence, after an exclusive nonnegative cursor, bounded to 1–1000
entries. Occurrence time does not determine append order and may differ from commit time. A read
needs no transaction, but on a context whose transaction was ended underneath EF it throws
`InvalidOperationException` before any query.
Scope keys are trusted opaque strings: non-blank and at most 200 characters; they grant no
authorization. The mapping names every column in `snake_case`. Under a PostgreSQL row-level
security policy on the partition column, `partition_key`, write exactly the tenant setting's value
([policy-only tables](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).
The transcript rejects a blank or longer key with an `ArgumentException` naming
the parameter.
Consumer filters can be composed through the returned native entity builder. PostgreSQL, SQL
Server and SQLite are verified at the
[provider-proof versions](../../../docs/compatibility.md#dependency-baseline) under their default
collations; SQL Server's ignores case, and its `=` ignores trailing spaces, in keys
([database support](../../../docs/compatibility.md#database-support)), and identity comparison
under custom collations needs its own proof.

Writes require the caller's open transaction and serialize per conversation. Sequence
allocation uses retained max+1 plus a unique database index; the index does not itself serialize
writers. An append saves its one entry through a short-lived context from `contexts`, on the
connection of `db` and in its transaction, without commit. It saves nothing else: the consumer saves
its own changes on `db` itself. Duplicate entry IDs fail with native database key errors; they are
not treated as successful idempotent writes. Consumers own logical-command
deduplication/reconciliation when required. After failure, discard failed state and recover from
committed rows. No automatic retry is performed.

A cancelled read or append throws `OperationCanceledException` with the caller's token on every
database. EF on SQL Server can report the cancelled statement as `SqlException`, `DbUpdateException` or
`InvalidOperationException`; that exception is then the inner one. A save guard's refusal after the
cancellation is reported in the same way, and nothing is saved. SQLite doesn't interrupt a wait for a
lock: there the call ends only when the lock is released or the command timeout passes. The
consumer's own save on `db` reports a cancellation as EF does.

The returned entry is not tracked by `db`: attach it before relating an entity of your own to it.
Settings made on the `db` instance at run time, such as `SetCommandTimeout`, do not apply to the
transcript's write; set them in the options the factory uses. When the context also uses
[`Gloaming.EventReactions`](../../Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md),
an append also dispatches the events waiting in the operation sink or in a `CollectSources` source.
Events of entities that `db` tracks (`CollectFrom`) wait for the caller's own save.

The save guard rejects retained modifications/deletions and foreign-partition inserts.
The mapping declares the `partitioned-records` save capability, which agent history and agent
checkpoints share. Register the capability once per context; without it
[a save may run no guard](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks). The guard resolves the partition key
only when a save inserts a partitioned record.
Raw SQL, bulk writes, privileged writers and schema changes require database permissions and
consumer controls. There is no retention/pruning or latest-message/model-context API. Reducing
working history does not alter this timeline; inspect the
[independent native agent composition](../../Gloaming.Agents/samples/AgentPersistenceDemo/README.md).
