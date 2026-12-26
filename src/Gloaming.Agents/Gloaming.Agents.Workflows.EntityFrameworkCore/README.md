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

// In the operation, with the injected DocumentsDbContext and IDbContextFactory<DocumentsDbContext>:
var store = new EfCheckpointStore<DocumentsDbContext>(
    db, contexts, partitionKey, conversationKey, cancellationToken: cancellationToken);
var checkpoints = NativeWorkflowExecution.Checkpoints(store); // Gloaming.Agents.Workflows
```

Register the guard once for each context: agent history and conversation transcripts share it. Without it,
[a save may run no guard](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks). Keep the factory
[scoped and without a pool](../../Gloaming.EntityFrameworkCore/README.md#the-context-factory-of-a-store). The table
comes with your own migrations.

## Guides

- [What both stores share](../README.md#what-both-stores-share): transactions, one turn at a time, cancellation,
  [keys](../README.md#keys) and what to do after a failure. Read it before you go live.
- [Document editor](../samples/AgentPersistenceDemo/README.md): history, checkpoints and a transcript in one
  transaction, behind a PostgreSQL advisory lock.

## Ordering, writes and recovery

Create a store for each operation. MAF's interface has no cancellation token, so the store uses the one from its
constructor for every call.

- **The store never decides which checkpoint is current.** Keep that in a row of your own, and update it in the
  transaction that commits the turn, or in a short one after it.
- **The order is the order of appending.** `RetrieveIndexAsync` returns the checkpoints of a session, oldest first, or
  only those that follow a given parent.
- **Two turns of one session at a time are not safe.** The store takes the highest stored sequence and adds one. A
  unique index refuses the second of two equal ones with `DbUpdateException`; it doesn't make writers wait.
- **A checkpoint is found only in its own partition, conversation and session.** Another one, a missing one and a parent
  that isn't there throw `KeyNotFoundException`. For the index, a parent of another session throws
  `ArgumentException`.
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

- **In a workflow turn, MAF reports the refusal as a failure of the turn.** `NativeWorkflowExecution` then throws
  [`WorkflowTurnFailedException`](../Gloaming.Agents.Workflows/README.md#when-a-turn-fails), with the refusal as its
  base exception.
- **Text takes more bytes than it seems to.** MAF's options for checkpoints escape every character outside ASCII, and
  some others such as `"`, as `\uXXXX`: six bytes for each UTF-16 code unit.
- **The size limits one checkpoint, not a conversation.** Every step of a workflow stores a full copy of its state. Keep
  the state small, and store large files elsewhere.
- **Reading doesn't measure.** A lower limit leaves stored checkpoints readable.

## Not supported

What the [family](../README.md#not-supported) leaves out.
