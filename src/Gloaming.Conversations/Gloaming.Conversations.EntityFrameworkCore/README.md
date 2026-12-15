# Ordered visible entries

`EfConversationTranscript<TContext>` retains append-only envelopes in the consumer's native
EF context. This .NET 11 EF Relational package has no agent framework or model vendor;
its one Gloaming dependency is the [EF save coordinator](../../Gloaming.EntityFrameworkCore/README.md).

```csharp
modelBuilder.ConfigureConversationTranscript("documents");

// Either register the guard with the EF save coordinator for this context:
services.AddConversationTranscriptValidation<DocumentsDbContext>(db => db.AdmittedPartitionKey);
services.AddDbContext<DocumentsDbContext>((provider, options) =>
    options.UseNpgsql(connection).ConfigureGloamingCapabilities<DocumentsDbContext>(provider));
// Or, in a context without the coordinator, call it from both native save paths:
this.ValidateConversationTranscriptChanges(admittedPartitionKey);

var transcript = new EfConversationTranscript<DocumentsDbContext>(db, partition, conversation);
// Existing caller transaction and serialized conversation write already established.
var entry = await transcript.AppendAsync(entryId, "document.proposed", 2,
    JsonSerializer.SerializeToElement(typedProposal, consumerJson), occurredAt, token);
var page = await transcript.ReadAsync(afterSequence: 0, maxCount: 100, cancellationToken: token);
```

The caller supplies a nonempty stable entry ID, nonblank type up to 100 characters, positive
schema version, defined JSON payload and occurrence time. The transcript stores and returns the
occurrence time converted to UTC (offset zero), so any offset is accepted. Serialization and
projection use native consumer adapters; the library imposes no DTO family, renderer,
action/version whitelist or localization. Payload text preserves the supplied JSON. The module
owns disclosure, authorship, accepted-business audit selection, schema/migrations and
SELECT/INSERT-only runtime grants.
Model/tool context is not automatically copied to visible entries.

Reads are oldest-first by sequence, after an exclusive nonnegative cursor, bounded to 1–1000
entries. Occurrence time does not determine append order and may differ from commit time.
Scope keys are trusted opaque strings: non-blank and at most 200 characters; they grant no
authorization. Under a PostgreSQL row-level security policy on the partition column, write
exactly the tenant setting's value
([policy-only tables](../../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).
The transcript rejects a blank or longer key with an `ArgumentException` naming
the parameter.
Consumer filters can be composed through the returned native entity builder. PostgreSQL is
verified at the [provider-proof version](../../../docs/compatibility.md#dependency-baseline);
identity comparison under other providers/collations needs its own proof.

Writes require the caller's existing transaction and serialize per conversation. Sequence
allocation uses retained max+1 plus a unique database index; the index does not itself serialize
writers. Appends flush all tracked changes without commit. Duplicate entry IDs fail with native
tracking/database key errors; they are not treated as successful idempotent writes. Consumers
own logical-command deduplication/reconciliation when required. After failure, discard failed
state and recover from committed rows. No automatic retry is performed.

Tracked-save validation rejects retained modifications/deletions and foreign-partition inserts.
The mapping declares the `conversation-transcript` save capability: a context that installs
`ConfigureGloamingCapabilities` must register it, and a context without the coordinator calls
the manual validator. The registered guard resolves the partition key only when a save inserts
an entry.
Raw SQL, bulk writes, privileged writers and schema changes require database permissions and
consumer controls. There is no retention/pruning or latest-message/model-context API. Reducing
working history does not alter this timeline; inspect the
[independent native agent composition](../../Gloaming.Agents/samples/AgentPersistenceDemo/README.md).
