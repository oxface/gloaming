# Gloaming.Conversations.EntityFrameworkCore

Stores the visible entries of a conversation in order, through your EF Core context. Entries are added and read, never
changed. A job of yours can delete old ones.

## When to use it

- Users see a timeline of messages, proposals or activities, which must stay as it was.
- An agent takes part, and its own history may be shortened without changing what users saw.

It stores no history for a model. For that, use
[`Gloaming.Agents.EntityFrameworkCore`](../../Gloaming.Agents/Gloaming.Agents.EntityFrameworkCore/README.md); nothing is
copied between the two.

## Install

```bash
dotnet add package Gloaming.Conversations.EntityFrameworkCore
```

It brings EF Core Relational ([version](../../../docs/compatibility.md#dependency-baseline)),
[`Gloaming.EntityFrameworkCore`](../../Gloaming.EntityFrameworkCore/README.md) and
[`Gloaming.Json`](../../Gloaming.Json/README.md), and no database provider.

## Example

```csharp
// In the context:
modelBuilder.ConfigureConversationTranscript("documents");

// In the registration:
services.AddDbContextFactory<DocumentsDbContext>(
    options => options.UseNpgsql(connection), ServiceLifetime.Scoped);
services.AddPartitionedRecordsSaveGuard<DocumentsDbContext>(db => db.AdmittedPartitionKey);
services.AddConversationTranscript<DocumentsDbContext>();

// In the operation, with the injected DocumentsDbContext db
// and ConversationTranscripts<DocumentsDbContext> transcripts:
var transcript = transcripts.Open(partitionKey, conversationKey);

await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
// Lock the conversation here, for example with a row lock on it.
var entry = await transcript.AppendAsync(
    entryId, "document.proposed", schemaVersion: 2,
    JsonSerializer.SerializeToElement(proposal), occurredAt, cancellationToken);
await transaction.CommitAsync(cancellationToken);

var latest = await transcript.ReadBeforeAsync(
    maxCount: 50, cancellationToken: cancellationToken);
```

Register the guard once for each context: agent history and agent checkpoints share it. Without it,
[a save may run no guard](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks). Keep the factory
[scoped and without a pool](../../Gloaming.EntityFrameworkCore/README.md#the-context-factory-of-a-store): an append
refuses a pooled one with `InvalidOperationException` and stores nothing. The table comes with your own migrations.

## Guides

- [Opening a transcript](#opening-a-transcript), with or without the registered service.
- [Adding an entry](#adding-an-entry), [reading](#reading) and [keys](#keys).
- [Removing old entries](#removing-old-entries), in a job of your own, which needs a second table.
- [Document editor](../../Gloaming.Agents/samples/AgentPersistenceDemo/README.md): a transcript beside an agent's history
  and checkpoints, in one transaction.

## Opening a transcript

`AddConversationTranscript<TContext>()` registers the scoped `ConversationTranscripts<TContext>`, which takes your
context and its `IDbContextFactory<TContext>`. A second call for the same context changes nothing. It registers neither
the factory nor the save guard, and without a factory the service fails to resolve. `Open` returns the
`EfConversationTranscript` of one conversation. You pass the keys, and the size limit if you need one, in each call. The
transcript uses the context of that scope, so open one for each operation.

Where no container builds your context, call the constructor. It takes the context and the factory, and then the same
arguments as `Open`:

```csharp
var transcript = new EfConversationTranscript<DocumentsDbContext>(
    db, contexts, partitionKey, conversationKey);
```

In the sections below, `db` is the context that the transcript reads through: the injected context of the scope, or the
one that you pass to the constructor.

## Adding an entry

An entry has an ID of yours, a type of at most 100 characters, the version of its payload's shape from 1, the payload as
JSON, and the time when it happened, which is stored and returned in UTC. An empty ID, a blank or longer type, a version
below 1 and an undefined payload are refused with an `ArgumentException`. What types and versions mean, who wrote an
entry and who may read it is yours to define.

- **An append needs your open transaction,** and commits nothing. Without one the append throws
  `InvalidOperationException`, also when it can tell that the transaction was ended without EF. It
  [can't always tell](../../Gloaming.EntityFrameworkCore/README.md#the-callers-transaction-for-capability-authors), so end
  transactions through EF.
- **It saves its one entry,** and the [head](#map-the-heads-first) of the conversation if you map the heads, and nothing
  else. It does so through a context of its own on the connection and in the transaction of
  `db`. You save your own changes on `db` yourself. `db` doesn't track the returned entry; attach it before you relate an
  entity of yours to it. Settings that you make on the `db` instance, such as `SetCommandTimeout`, don't apply to the
  append; set them in the options of the factory.
- **You let one append to a conversation run at a time.** An append takes the highest sequence and adds one, so two at
  once can choose the same sequence. A unique index keeps the conversation from storing it twice, but doesn't run
  the appends one after the other. On PostgreSQL, the second insert of one sequence waits for the transaction of the first.
  It fails with `DbUpdateException` if the first commits its row, and can succeed if the first rolls back. Code that waits
  for both appends before it commits can hang. The index can't refuse a sequence whose entry was deleted; the
  [heads](#map-the-heads-first) do that. With them, the refusal is often a `DbUpdateConcurrencyException`, which derives
  from `DbUpdateException`. In a `Snapshot` transaction on SQL Server, EF wraps it in an `InvalidOperationException`.
- **An ID that the conversation already has is refused** by the database, with `DbUpdateException`. The transcript doesn't
  treat it as a repeated call that succeeded.
- **The payload is stored as given, and only its size and encoding are checked.** More than 1 MiB of UTF-8 text, or your
  own `maxPayloadBytes`, and invalid UTF-8 throw `JsonException` before a query runs. The other limits of the
  [admission rule](../../Gloaming.Json/README.md#admission-rule), such as nesting, are not applied. Call
  `JsonAdmission.Admit` first if you need them.
- **An append is refused while an event is pending that its save can see.** This concerns a context that also uses
  `Gloaming.EventReactions`, which
  [doesn't support context factories](../../Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md#one-instance-of-the-context).
  The transcript needs one, so this is what happens and not a supported combination. With the registration above, the save
  of an append sees the events raised through the operation's `IEventSink`, and those in the buffers that it collects
  through `CollectSources`, such as the buffer of a scoped object that your code and the source share. While one waits, an
  append that isn't cancelled throws `InvalidOperationException` and stores nothing. Save `db` first, in the open
  transaction, which handles the event. An event of an entity that only `db` tracks, from `CollectFrom`, is not seen by
  the append's own context: the append goes through, and the event waits for your save.

A cancellation that stops an append or a read throws `OperationCanceledException` with your token. It wins over a refusal
by the save guard or because of a pending event, when the token is cancelled by then
([the caller's cancellation](../../Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors)).
When your context factory ends, after you cancelled, with a cancellation of another token or with an
exception that has a `DbException` in its chain, that exception is the inner one. Any other failure
of the factory is thrown as it is. A cancelled append can already have written its entry in your
transaction, so roll that back. An unrelated database error that arrives after the cancellation is
reported the same way, so read the inner exception before you append again.

After a failure, roll the transaction back, throw the context away and continue from what is committed. Where EF makes no
savepoint, as on SQL Server with multiple active result sets, a refused append can already have written its entry in the
transaction. Nothing is retried.

## Reading

| Method | It returns |
| --- | --- |
| `ReadAsync(afterSequence, maxCount)` | The first entries after a sequence. 0, the default, starts at the first entry. |
| `ReadBeforeAsync(beforeSequence, maxCount)` | The newest entries before a sequence. Null, the default, starts at the end. |
| `ReadAllAsync()` | Every entry, as an async stream. |

All of them return the oldest entry first. The order is that of the appends; the time of an entry plays no part in it. A
page has at most 100 entries unless you ask for another number from 1 to 1000. An empty page means that no entry follows,
or precedes, the sequence. A `maxCount` outside its range, an `afterSequence` below 0 and a `beforeSequence` below 1 throw
`ArgumentOutOfRangeException`.

```csharp
// The newest page, then the page before it.
var latest = await transcript.ReadBeforeAsync(maxCount: 50, cancellationToken: cancellationToken);
if (latest.Count > 0)
{
    var earlier = await transcript.ReadBeforeAsync(latest[0].Sequence, 50, cancellationToken);
}

// The whole conversation, from the first entry to the last.
await foreach (var entry in transcript.ReadAllAsync(cancellationToken))
    Show(entry);
```

`ReadAllAsync` reads page by page:

- **Each page is a query of its own,** for at most 100 entries. No reader stays open between two entries, so you can use
  `db` while you handle one. Only one page is in memory, unless you collect the entries. Don't collect a conversation that
  can be very long; page through it with `ReadAsync` or `ReadBeforeAsync` instead.
- **It is no snapshot.** It ends when a query finds no further entry, so it also returns an entry that is committed while
  it runs. Entries that are [deleted](#removing-old-entries) while it runs can be missing. If you need a snapshot, read
  in a transaction with an isolation level that gives one.

For the last entry of one type, query the mapped table. The database then looks for it in one statement:

```csharp
var lastProposal = await db.Set<ConversationEntry>().AsNoTracking()
    .Where(x => x.PartitionKey == partitionKey && x.ConversationKey == conversationKey
        && x.Type == "document.proposed")
    .OrderByDescending(x => x.Sequence)
    .FirstOrDefaultAsync(cancellationToken);
```

`ReadBeforeAsync(maxCount: 1)` returns the last entry of any type.

A read needs no transaction, unless your context needs one for another reason, such as PostgreSQL row security. When it
can tell that the transaction of `db` was ended without EF, it throws `InvalidOperationException` before a query runs. A
read doesn't measure payloads, so a lower size limit leaves stored entries readable.

## Removing old entries

Nothing deletes entries by itself, and there is no default age. An application that removes none needs nothing from this
section.

### Map the heads first

The head of a conversation is the highest sequence that it has used. Map the heads beside the transcript, in every context
that appends, and create a migration:

```csharp
modelBuilder.ConfigureConversationTranscript("documents");
modelBuilder.ConfigureConversationHeads("documents");
```

Each append then also saves the head, in the table `conversation_heads`, and is refused when another append has changed it
meanwhile. So **no sequence is used twice,** at any isolation level and also when two appends overlap, as long as the
application:

- maps the heads as this section says, in every context that appends;
- hides neither the head nor the highest stored entry of a conversation from an append;
- has finished the changeover below before the first removal;
- rolls back the transaction of a refused append.

Without the heads, an append that works from an older view could take the sequence of a removed entry. Its entry would stand
before newer ones, where a reader that is already past them never sees it. `DeleteBatchAsync` therefore throws
`InvalidOperationException` before a command runs when the model of its context doesn't map the heads. It sees no other
context and no other host.

**All contexts that append to one transcript share one table of heads.** This includes the contexts that the factory creates.
Map the same schema and table in each, leave `LastSequence` the concurrency token that the mapping makes it, and give the keys
the same conversions and collations as those of the transcript.

**An append must see the highest stored entry of its conversation, and the head.** Neither a query filter nor a row security
policy may hide one of them from a context that appends, also when the entry is old and your own screens hide it. An append
that can't see that entry takes a used sequence when the head is missing or behind, also after the changeover. One that
can't see the head counts from the entries and then fails on the primary key. So hide old entries in the queries of your
screens, or with a filter in a context that doesn't append.

Introduce the heads in this order:

1. Apply the migration. An append with the heads mapped fails before that.
2. Give the application's login `SELECT`, `INSERT` and `UPDATE` on the table. `UPDATE` on the column `last_sequence` is
   enough. Without it, the first append to a conversation works and the second one fails. Under PostgreSQL row security, add
   the policy: `ConfigureConversationHeads` returns the builder for
   [`HasRlsPolicy`](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables) with
   `nameof(ConversationHead.PartitionKey)`.
3. Deploy every host that appends, and stop the old ones. An append without the mapping doesn't change the head.
4. **Pause all appends once.** When no old host is left, let every open transaction that can append end, on the new hosts
   too, before the next one begins. A transaction that read before the last append of an old host could otherwise still take
   the sequence of a removed entry, because that append left the head as it was.
5. Resume the appends, and start the removal.

Existing conversations need no data migration. The first append to one creates its head from the highest stored entry. An
append takes the higher of the head and the stored entries, so it also corrects a head that fell behind.

### Delete a batch

One call deletes one batch of old entries from all conversations of a partition, in a transaction that you begin and
commit:

```csharp
int deleted;
do
{
    await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
    deleted = await ConversationTranscriptRetention.DeleteBatchAsync(
        db, partitionKey, occurredBefore, batchSize: 500, cancellationToken);
    await transaction.CommitAsync(cancellationToken);
}
while (deleted == 500);
```

- **It takes the oldest entries first,** by the time that you gave them, and at most `batchSize`, from 1 to 1000. An entry
  exactly at the cutoff stays. A cutoff in the future isn't refused.
- **The last entry of each conversation always stays,** however old it is. The last one is the one with the highest
  sequence, also when its time is not the latest.
- **It needs your open transaction,** and commits nothing. Without one, beside an ambient `TransactionScope` and in a
  transaction that reads uncommitted entries, it throws `InvalidOperationException` before a command runs. The last kind
  could count an append that rolls back later, and delete the last entry that is committed. As for an append, end
  transactions through EF.
- **Appends can go on meanwhile.** The removal neither reads nor writes the heads.
- **An append and a removal can wait for each other's transaction** on SQL Server, with `READ_COMMITTED_SNAPSHOT` off, or
  when a batch is large against its partition and SQL Server locks whole pages. On SQLite, only one of the two
  transactions can be open. So keep the transaction to one batch.
- **Run one removal of a partition at a time.** Two at once can choose the same entries, and one then waits for the other
  and deletes fewer than `batchSize`.
- **It is one `DELETE` statement.** It doesn't go through `SaveChanges`, so no save guard runs, and `db` keeps the entries
  that it already tracks. If rows of your own refer to entries, your foreign keys decide what happens to them.

After a failure or a cancellation, roll back. Then run the job again: it deletes what is left.

### The login of the job

Give the job a login of its own, with `SELECT` and `DELETE` on the table, and on PostgreSQL `USAGE` on the schema. The
application's login keeps only `SELECT` and `INSERT` there. The job's login needs no right on the table of the heads, but
the context that it uses must map them. Under PostgreSQL row security, the job's login also needs policies for `SELECT` and
for `DELETE` that admit the same entries. An entry that it can read but not delete can fill a batch on every run, and the
call then returns 0 while old entries remain.

### What readers see

- A reader whose `ReadAsync` cursor lies in the removed part continues with the next entry that is left. It isn't told of
  the gap.
- The ID of a removed entry can be appended again.

### Removing a whole conversation

To remove a whole conversation, its last entry included, delete its rows yourself, after the
[changeover](#map-the-heads-first). You decide about its head:

- **Keep the head** whenever the conversation key can be used again. The numbering then continues, and a reader with an old
  cursor misses nothing. **The head must be up to date before you delete the last entry,** because it is then all that is
  left to count from. It can be missing or too low when nothing was appended to the conversation since the changeover. In
  that case, append one more entry first, such as one that says that the conversation was closed, and commit it. This
  brings the head up to date. Then delete the entries.
- **Delete the head too** only when no reader keeps a cursor of the conversation and no append to it is open. The numbering
  then starts at 1 again, as for a new conversation. A conversation key that holds personal data is a reason to delete it.

Without the heads mapped, the numbering starts at 1 again.

### An index for large tables

The mapping has no index on the time, because each append would have to maintain it, also where nothing is ever removed.
Without one, a batch can read the whole table. Add the index for a large table in your model, and create a migration:

```csharp
modelBuilder.ConfigureConversationTranscript("documents")
    .HasIndex(x => new { x.PartitionKey, x.OccurredAt, x.Sequence })
    .HasDatabaseName("ix_conversation_entries_occurred_at");
```

On PostgreSQL and SQL Server, a batch that is small against its partition then reads only its own entries. For a larger
one, the database can decide that reading the partition or the table costs less. A batch also steps over the old last
entries that it keeps, so many conversations that ended long ago make it slower. On SQLite the index finds the entries, but
the delete still goes through the whole table once for each batch. Add it there also when conversations are long: without
it, a batch takes longer the longer they are, and it holds the only write lock meanwhile.

On SQLite, times are stored as text, and the cutoff is compared with that text. It is right for times in UTC, which is what
an append stores. If you insert rows without `AppendAsync`, store their times in UTC too. On every database, a conversion
that you map for the time must keep the order of times, or a removal takes the wrong entries.

## Keys

The partition and conversation keys are your strings. They are not blank, have at most 200 characters, hold no
character below U+0020 (such as a tab or a line break) and no unpaired surrogate, and don't end in a space; another key
throws an `ArgumentException` that names the parameter. **They grant no access:** check first that the caller may use the
partition and the conversation.

- The limit is 200 UTF-16 code units because SQL Server allows 900 bytes in a clustered primary key.
  Two keys of 256 units take 1,024 bytes before the 16-byte ID.
- The database compares them. SQL Server's default collation ignores case, so two keys that differ only there read each
  other's entries
  ([database support](../../../docs/compatibility.md#database-support)), and a removal for one deletes those of the
  other. Collations other than the databases' defaults are untested.
- The store checks the keys you supply. It does not check the keys of rows that the database
  matches. On SQL Server, a read for `demo` can also find rows stored under `demo ` because
  `=` ignores trailing spaces under every collation.
- Under a PostgreSQL row security policy on `partition_key`, the partition key must be exactly the value of the tenant
  setting. With another spelling, an append is refused, and a read finds nothing and doesn't say why
  ([policy-only tables](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).
- The primary key is named `pk_<table>` and the sequence index `ix_<table>_sequence`. The table of the heads has only
  the primary key. The mappings count UTF-8 bytes against EF's identifier limit, even on SQL Server. The name of the
  transcript's table can take 51 bytes on PostgreSQL, 116 on SQL Server and 32,755 on SQLite, and that of the heads 60,
  125 and 32,764.

## Changes outside the guard

The [save guard](../../Gloaming.EntityFrameworkCore/README.md#partitioned-records-for-capability-authors) refuses to change
or delete an entry through the change tracker, and to insert one for another partition. SQL, bulk writes and privileged
logins go around it, so give the application's login only `SELECT` and `INSERT` on the table. The guard doesn't cover
the [heads](#map-the-heads-first), which each append changes: don't write them yourself.
[Removing old entries](#removing-old-entries) goes around it on purpose, under a login of its own.

## Not supported

- Building the input of a model from a transcript.
- A schedule for the removal of old entries, and an export of them. Page through the table with a query of your own.
- Recognizing a repeated call. Look the ID up first, or use
  [command receipts](../../Gloaming.CommandReceipts/README.md).
