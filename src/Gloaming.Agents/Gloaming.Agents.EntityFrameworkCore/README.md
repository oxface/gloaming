# Gloaming.Agents.EntityFrameworkCore

Stores the chat history of a Microsoft Agent Framework (MAF) agent through your EF Core context, as one immutable
snapshot for each successful run.

## When to use it

- A MAF agent must continue a conversation in another process or on another day.
- A session that you restore from an earlier state must see the history that it had then, and nothing later.

The history is what the model works from. What your users see belongs in a
[transcript](../../Gloaming.Conversations/Gloaming.Conversations.EntityFrameworkCore/README.md) of its own.

## Install

```bash
dotnet add package Gloaming.Agents.EntityFrameworkCore
```

It brings MAF's abstractions, EF Core Relational,
[`Gloaming.AdoNet`](../../Gloaming.AdoNet/README.md) and
[`Gloaming.EntityFrameworkCore`](../../Gloaming.EntityFrameworkCore/README.md)
([versions](../../../docs/compatibility.md#dependency-baseline)). It brings no workflow package, database provider or
model client.

## Example

```csharp
// In the context:
modelBuilder.ConfigureAgentHistory("documents");

// In the registration:
services.AddDbContextFactory<DocumentsDbContext>(
    options => options.UseNpgsql(connection), ServiceLifetime.Scoped);
services.AddPartitionedRecordsSaveGuard<DocumentsDbContext>(db => db.AdmittedPartitionKey);
services.AddAgentHistory<DocumentsDbContext>();

// In the operation, with the injected AgentHistory<DocumentsDbContext> history:
var provider = history.Open(partitionKey, conversationKey, agentKey: "editor");
var agent = new ChatClientAgent( // From the package Microsoft.Agents.AI
    chatClient, new ChatClientAgentOptions { Name = "Editor", ChatHistoryProvider = provider });
```

Register the guard once for each context: agent checkpoints and conversation transcripts share it. Without it,
[a save may run no guard](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks). Keep the factory
[scoped and without a pool](../../Gloaming.EntityFrameworkCore/README.md#the-context-factory-of-a-store). The table
comes with your own migrations.

## Guides

- [Opening a provider](#opening-a-provider), with or without the registered service.
- [The rules of a write](#the-rules-of-a-write), [snapshots and sessions](#snapshots-and-sessions) and the
  [size of a snapshot](#size-of-a-snapshot).
- [Removing old snapshots](#removing-old-snapshots), in a job of your own.
- [What both stores share](../README.md#what-both-stores-share): the reasons and details behind those rules.
- [Document editor](../samples/AgentPersistenceDemo/README.md): history, checkpoints and a transcript in one
  transaction.

## Opening a provider

`AddAgentHistory<TContext>()` registers the scoped `AgentHistory<TContext>`, which takes your context and its
`IDbContextFactory<TContext>`. A second call for the same context changes nothing. It registers neither the factory
nor the save guard, and without a factory the service fails to resolve. `Open` returns an `EfChatHistoryProvider` for
one agent in one conversation. You pass the keys, and the reducer, the serializer options, the size limit and the clock
if you need them, in each call. The provider uses the context of that scope, so open one for each operation.

Where no container builds your context, call the constructor. It takes the context and the factory, and then the same
arguments as `Open`:

```csharp
var provider = new EfChatHistoryProvider<DocumentsDbContext>(
    db, contexts, partitionKey, conversationKey, agentKey: "editor");
```

In the rules below, `db` is the context that the provider reads through: the injected context of the scope, or the one
that you pass to the constructor.

## The rules of a write

- **One turn of a conversation at a time.** The provider doesn't enforce it. Hold a lock or a lease of your own for the
  whole turn.
- **In your open transaction on `db`, a snapshot commits or rolls back with it.** Without a transaction it commits at
  once, by itself.
- **A pooled factory is refused:** the write throws `InvalidOperationException` and stores nothing.
- **A cancellation that stops a call throws `OperationCanceledException` with your token.** Without
  a transaction, the snapshot can have been stored all the same, and your `IChatReducer` can have
  called a model.
- **Your reducer and your context factory** can end, after you cancelled, with a cancellation of
  another token or with an exception that has a `DbException` in its chain. You then get your
  cancellation with that exception inside. Any other failure of theirs is thrown as it is.
- **Read the inner exception before you repeat a cancelled call.** An unrelated database error that
  arrives after the cancellation is reported the same way.
- **After a failure or a commit whose outcome you don't know,** throw away the session and the context, and rebuild them
  from what you committed last.
- **While an event reaction is pending** in the operation's sink, or in a buffer that the save of the write collects,
  such as a shared scoped one, a write throws `InvalidOperationException` and stores nothing
  ([what to do](../README.md#what-both-stores-share)). If the token is cancelled by then, you get the cancellation
  instead.
- **The partition, conversation and agent keys** are not blank, have at most 200 characters, hold no character below
  U+0020 and no unpaired surrogate, and don't end in a space. Another key throws an `ArgumentException`. They grant no
  access ([keys](../README.md#keys)).

## Snapshots and sessions

The MAF session holds only the key of its history and the ID of one snapshot, under the state key `gloaming:history:`
and your agent key. Agents with different keys keep separate histories. Create a provider for each operation, and
never share a `DbContext` between runs.

- **Each successful run adds a snapshot with all messages.** MAF doesn't store the history of a run that failed.
- **A restored session reads exactly its snapshot,** within its partition, conversation, agent and session. If you run
  an earlier session again, its new snapshot starts a branch. It never sees the messages of the abandoned one.
- **A missing snapshot is an error,** `InvalidOperationException`. The provider doesn't fall back to the latest history
  or to an empty one. A snapshot that can't be read as messages any more throws `InvalidDataException`, which names
  the snapshot ID.
- **A restored session is checked too:** a session key that breaks the [rule for keys](../README.md#keys) throws an
  `ArgumentException` for `session`.

The messages are stored as JSON text with MAF's serializer options, so tool calls and results keep their types and
order. You can pass options of your own as `serializerOptions`; the provider copies them, but not the converters and
resolvers in them. If those can change or are shared, keeping them safe to use is yours. Don't rewrite the stored text
or change the order of its properties.

An `IChatReducer` passed as `reducer` shortens each new snapshot before it is stored. It doesn't touch a transcript.

## Size of a snapshot

`maxSnapshotBytes` limits the UTF-8 bytes of one snapshot's JSON text, 8 MiB unless you set it, and at least 1. A larger
one throws `AgentHistorySnapshotTooLargeException`, with `Bytes` and `MaxBytes`. Nothing is stored, and the session
keeps its previous snapshot.

- **The refusal comes after the model has answered.** Limit the input, and choose a reducer that keeps the history well
  below the limit. A reducer limits what it counts, such as messages, and not their bytes.
- **Text can take more bytes than it seems to.** MAF's options store most text as it is, in up to three bytes for each
  UTF-16 code unit. Control characters, emoji and some others are escaped as `\uXXXX` and take six.
- **It limits one snapshot, not a conversation.** Every run stores a full copy.
- **Reading doesn't measure.** A lower limit leaves stored snapshots readable; the next one has to fit it.

## Removing old snapshots

Nothing deletes snapshots by itself. `AgentHistoryRetention.DeleteBatchAsync` deletes one batch of old ones from a
conversation, for all of its agents and agent sessions, in your transaction:

```csharp
// The sessions of this conversation that can still run, as you stored them.
string[] current = [.. sessions.SelectMany(AgentHistoryRetention.ReadSnapshotIds)];
int deleted = await AgentHistoryRetention.DeleteBatchAsync(
    db, partitionKey, conversationKey, current,
    keepNewest: 1, recordedBefore, batchSize: 100, cancellationToken);
```

- **A session whose snapshot is deleted can't run any more,** so name the snapshot of each one that can.
  `ReadSnapshotIds` takes a session from `SerializeSessionAsync`, or a workflow checkpoint, as a `JsonElement`. It
  returns the IDs of the snapshots that it names, for every agent key, and nothing for a session that
  [only refers to a checkpoint](../README.md#a-workflow-hosted-as-an-agent).
- **The newest `keepNewest` snapshots of each agent session stay,** by `recorded_at`. Hosts whose clocks differ can
  store a later snapshot with an earlier time, which is one more reason to name the current one. Snapshots with the
  same time as the last one to keep stay too.

Read [removing old rows](../README.md#removing-old-rows) first: what else can refer to a snapshot, the lock that the
job holds, the rights of its login and what a late call gets.

## Not supported

- What the [family](../README.md#not-supported) leaves out.
- Showing or keeping the input of a failed run. Record it yourself if you need it.
