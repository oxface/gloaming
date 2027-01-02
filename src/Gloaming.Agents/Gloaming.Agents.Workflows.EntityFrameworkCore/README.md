# Gloaming.Agents.Workflows.EntityFrameworkCore

Stores the checkpoints of Microsoft Agent Framework (MAF) workflows through your EF Core context, as MAF's
`ICheckpointStore<JsonElement>`.

## When to use it

- A workflow waits for an answer, for example a review, and continues later or in another process.
- Its checkpoints belong in your database, beside your own rows and in the same transaction if you want.

## Install

```bash
dotnet add package Gloaming.Agents.Workflows.EntityFrameworkCore
```

It brings MAF's workflows, EF Core Relational and
[`Gloaming.EntityFrameworkCore`](../../Gloaming.EntityFrameworkCore/README.md)
([versions](../../../docs/compatibility.md#dependency-baseline)), and no database provider. To run the workflow, add
[`Gloaming.Agents.Workflows`](../Gloaming.Agents.Workflows/README.md) or use MAF directly.

## Example

```csharp
// In the context:
modelBuilder.ConfigureAgentCheckpoints("documents");

// In the registration:
services.AddDbContextFactory<DocumentsDbContext>(
    options => options.UseNpgsql(connection), ServiceLifetime.Scoped);
services.AddPartitionedRecordsSaveGuard<DocumentsDbContext>(db => db.AdmittedPartitionKey);
services.AddAgentCheckpoints<DocumentsDbContext>();

// In the operation, with the injected AgentCheckpoints<DocumentsDbContext> checkpoints:
var store = checkpoints.Open(partitionKey, conversationKey, cancellationToken: cancellationToken);
var events = await NativeWorkflowExecution.StartAsync( // Gloaming.Agents.Workflows
    graph, input, store, cancellationToken: cancellationToken);
```

Register the guard once for each context: agent history and conversation transcripts share it. Without it,
[a save may run no guard](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks). Keep the factory
[scoped and without a pool](../../Gloaming.EntityFrameworkCore/README.md#the-context-factory-of-a-store). The table
comes with your own migrations.

## Guides

- [Opening a store](#opening-a-store), with or without the registered service.
- [The rules of a write](#the-rules-of-a-write), [ordering and reading](#ordering-and-reading) and
  [what is stored](#what-is-stored).
- [Removing old checkpoints](#removing-old-checkpoints), in a job of your own.
- [What both stores share](../README.md#what-both-stores-share): the reasons and details behind those rules.
- [Document editor](../samples/AgentPersistenceDemo/README.md): history, checkpoints and a transcript in one
  transaction, behind a PostgreSQL advisory lock.

## Opening a store

`AddAgentCheckpoints<TContext>()` registers the scoped `AgentCheckpoints<TContext>`, which takes your context and its
`IDbContextFactory<TContext>`. A second call for the same context changes nothing. It registers neither the factory
nor the save guard, and without a factory the service fails to resolve. `Open` returns the `EfCheckpointStore` of one
conversation. You pass the keys and the token, and the size limit and the clock if you need them, in each call. The
store uses the context of that scope, so open one for each operation.

Where no container builds your context, call the constructor. It takes the context and the factory, and then the same
arguments as `Open`:

```csharp
var store = new EfCheckpointStore<DocumentsDbContext>(
    db, contexts, partitionKey, conversationKey, cancellationToken: cancellationToken);
```

In the rules below, `db` is the context that the store reads through: the injected context of the scope, or the one that
you pass to the constructor.

## The rules of a write

The exceptions below are those of the store. In a workflow turn, MAF reports a checkpoint that the store couldn't write
as [a failure of the turn](../Gloaming.Agents.Workflows/README.md#when-a-turn-fails), except in the superstep in which
an executor halts the workflow.

- **One turn of a conversation at a time.** Hold a lock or a lease of your own for the whole turn. The store takes the
  highest stored sequence of the session and adds one, so two turns at once can choose the same sequence. A unique index
  keeps the session from storing it twice, but doesn't run the turns one after the other, and doesn't notice two turns
  that chose different sequences. On PostgreSQL, the second insert of one sequence waits for the transaction of the
  first. It fails with `DbUpdateException` if the first commits its row, and can succeed if the first rolls back. Code
  that waits for both writes before it commits can hang.
- **In your open transaction on `db`, a checkpoint commits or rolls back with it.** Without a transaction it commits at
  once, by itself.
- **A pooled factory is refused:** the write throws `InvalidOperationException` and stores nothing.
- **A cancellation that stops a call throws `OperationCanceledException` with the store's token.** MAF's
  interface has none, so the store uses the one that you opened it with for every call. Open a store for each operation.
  Without a transaction, the checkpoint can have been stored all the same.
- **Give the store the token of the turn.** The turn can't see another one. When that is cancelled during a write and
  yours isn't, the write failed: `NativeWorkflowExecution` throws `WorkflowTurnFailedException` with the store's
  cancellation inside, not an `OperationCanceledException`. A store without a token doesn't stop its calls when you cancel the turn.
- **Your context factory** can end, after you cancelled, with a cancellation of another token or
  with an exception that has a `DbException` in its chain. You then get your cancellation with that
  exception inside. Any other failure of the factory is thrown as it is.
- **Read the inner exception before you repeat a cancelled call.** An unrelated database error that
  arrives after the cancellation is reported the same way.
- **After a failure or a commit whose outcome you don't know,** throw away the workflow run and the context, and rebuild
  them from the checkpoint that you committed last.
- **While an event reaction is pending** in the operation's sink, or in a buffer that the save of the write collects,
  such as a shared scoped one, a write throws `InvalidOperationException` and stores nothing
  ([what to do](../README.md#what-both-stores-share)). If the token is cancelled by then, you get the cancellation
  instead.
- **The partition, conversation and session keys** are not blank, have at most 200 characters, hold no character below
  U+0020 and no unpaired surrogate, and don't end in a space. Another key throws an `ArgumentException`. They grant no
  access ([keys](../README.md#keys)).

## Ordering and reading

- **The store never decides which checkpoint is current.** Keep that in a row of your own, and update it in the
  transaction that commits the turn, or in a short one after it.
- **The order is the order of appending.** `RetrieveIndexAsync` returns the checkpoints of a session, oldest first. With
  a parent, it returns only that parent's direct children, also when the parent itself was
  [removed](#removing-old-checkpoints). A parent that has none gives an empty result, and one of another session throws
  `ArgumentException`.
- **A checkpoint is found only in its own partition, conversation and session.** Reading another one or a missing one
  throws `KeyNotFoundException`, and so does creating one under a parent that isn't there.
- **A stored checkpoint that isn't JSON any more** throws `InvalidDataException`, which names the checkpoint ID.

## What is stored

The JSON text exactly as MAF wrote it. Keep the column as text: PostgreSQL's `jsonb` changes the order of properties, and
MAF expects `$type` first. Options that allow it later are not known to cover every nested value.

A write refuses these, and stores nothing:

| Checkpoint | Exception |
| --- | --- |
| Its text contains invalid UTF-8 | `JsonException` |
| It is nested deeper than 64 objects and arrays, also when MAF's options allow more | `JsonException` |
| It is larger than `maxCheckpointBytes`: 8 MiB of UTF-8 text unless you set it, and at least 1 | `AgentCheckpointTooLargeException`, with `Bytes` and `MaxBytes` |

- **In a workflow turn, MAF reports the refusal as a failure of the turn,** except after a halt. For a reported one,
  `NativeWorkflowExecution` throws
  [`WorkflowTurnFailedException`](../Gloaming.Agents.Workflows/README.md#when-a-turn-fails), with the refusal as its
  base exception.
- **Text takes more bytes than it seems to.** MAF's options for checkpoints escape every character outside ASCII, and
  some others such as `"`, as `\uXXXX`: six bytes for each UTF-16 code unit.
- **The size limits one checkpoint, not a conversation.** Every step of a workflow stores a full copy of its state. Keep
  the state small, and store large files elsewhere.
- **Reading doesn't measure.** A lower limit leaves stored checkpoints readable.

## Removing old checkpoints

Nothing deletes checkpoints by itself. `AgentCheckpointRetention.DeleteBatchAsync` deletes one batch of old ones from
a conversation, for all of its workflow sessions, in your transaction:

```csharp
int deleted = await AgentCheckpointRetention.DeleteBatchAsync(
    db, partitionKey, conversationKey, [new CheckpointInfo(row.SessionId, row.CheckpointId)],
    keepNewest: 1, recordedBefore, batchSize: 100, cancellationToken);
```

- **A deleted checkpoint can't be resumed,** so name each one that can be: the current one in your own row, and that
  of every request that waits for an answer. The session of a
  [workflow hosted as an agent](../README.md#a-workflow-hosted-as-an-agent) can refer to one too.
- **The newest `keepNewest` checkpoints of each workflow session stay,** by their sequence. `keepNewest` is at least
  1, because the checkpoint with the highest sequence has to stay: the next one counts from it, and without it the
  numbering would start at 1 again.

Read [removing old rows](../README.md#removing-old-rows) first: what else can refer to a row, the lock that the job
holds, the rights of its login and what a late call gets.

### How old a checkpoint has to be

**Choose an age of more than twice the longest time for which a transaction that writes checkpoints stays open, plus
the largest difference between the clocks of your hosts.** Where turns write without a transaction, the longest write
counts instead. An age of days is safe for turns that take minutes.

A write takes the highest sequence that it sees and adds one. If it works from a view that is older than some
checkpoints, and those are removed before it saves, it can take the sequence of a removed one. Its checkpoint then
stands before newer ones: `RetrieveIndexAsync` returns it in the wrong place, and a later removal takes it for an old
one. It can still be read by its ID, and it stays while you name it or while it is younger than the age.

- **Twice,** because two transactions can follow each other: the one that wrote the removed checkpoint, which others
  see only after its commit, and the late one, which began to read just before that commit.
- **The clocks,** because `recorded_at` is the time of the host that wrote the checkpoint, and the cutoff usually that
  of the host that runs the job.
- **A lock doesn't replace the age.** In a PostgreSQL transaction at `RepeatableRead` or `Serializable`, a turn that
  waits for its lock can already have the older view.

The operation can't check this, and doesn't refuse a younger cutoff. SQL Server at `Snapshot` and SQLite refuse such a
late write themselves. PostgreSQL at any level and SQL Server at `ReadCommitted` store it.

## Not supported

What the [family](../README.md#not-supported) leaves out.
