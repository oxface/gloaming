# Agents family

Durable state for agents and workflows of the Microsoft Agent Framework (MAF), in your own EF Core context. MAF
owns the agents, the workflow execution, the messages, the sessions and the form of a checkpoint. The packages
choose no model vendor.

| Package | Use it for |
| --- | --- |
| [Gloaming.Agents.EntityFrameworkCore](Gloaming.Agents.EntityFrameworkCore/README.md) | The chat history of an agent, one immutable snapshot for each successful run. It references no workflow package. |
| [Gloaming.Agents.Workflows](Gloaming.Agents.Workflows/README.md) | Starting and resuming a workflow in process, one turn at a time, with one failure rule. It references no EF Core. |
| [Gloaming.Agents.Workflows.EntityFrameworkCore](Gloaming.Agents.Workflows.EntityFrameworkCore/README.md) | The checkpoints of a workflow. |

What the user sees of a conversation is a separate record: the transcript of the
[Conversations family](../Gloaming.Conversations/README.md), which doesn't reference MAF. Neither an agent's history
nor its checkpoints are copied to it, and neither is a business audit. An AI agent is a program that runs, not the
trusted [actor](../Gloaming.ActorIdentity/README.md) of an operation, and it gives nobody a permission.

The [document editor](samples/AgentPersistenceDemo/README.md) uses all three packages with a transcript. The
[test guide](../../tests/README.md#maintained-suites) lists the suites, and
[compatibility](../../docs/compatibility.md#database-support) the databases and what is proven on each.

## What both stores share

The history provider and the checkpoint store follow the same rules. Each package registers a scoped service that opens
its store on the context of the operation, `db` below: `AddAgentHistory<TContext>()` and
`AddAgentCheckpoints<TContext>()`. The constructors take `db` and its context factory themselves.

- **A write saves its one row and nothing else.** It goes through
  [a context of its own](../Gloaming.EntityFrameworkCore/README.md#the-context-factory-of-a-store), on the
  connection of `db`. You save your own changes on `db` yourself. Settings that you make on the `db` instance, such
  as `SetCommandTimeout`, don't apply to the write; set them in the options of the factory.
- **In your transaction, the row commits or rolls back with it.** A store never commits it.
- **Without a transaction, each write commits at once.** So a turn doesn't have to hold a transaction and its row
  locks while a model answers. A row that a turn wrote before it failed stays, and your own record of the current
  checkpoint or session decides whether anything refers to it. A context that needs a transaction for another
  reason, such as writes under PostgreSQL row security, still needs one here.
- **You let one turn of a conversation run at a time.** A lock that lasts as long as a transaction, such as
  `pg_advisory_xact_lock`, can't cover a turn without one. Use a lock or a lease there that outlives a save: a
  session-level advisory lock on a connection that you keep open, or a lease row of your own.
- **End your transaction through EF.** When a store can tell that the transaction of `db` was committed, rolled back or
  disposed without EF, a read or a write throws `InvalidOperationException` before it sends a command, instead of going
  on without a transaction. It can't always tell, for example after a `COMMIT` as SQL text on SQLite, or when Npgsql
  uses the same transaction object again
  ([the limits](../Gloaming.EntityFrameworkCore/README.md#the-callers-transaction-for-capability-authors)).
- **A cancellation that stops a call throws `OperationCanceledException` with your token.** It wins over a refusal by the
  save guard or because of a pending event, when the token is cancelled by then. An unrelated
  database error that arrives after the cancellation is reported the same way, so read the inner
  exception before you repeat the call. Without a transaction, a cancelled write can have been
  stored; see
  [the caller's cancellation](../Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors).
- **A write is refused while an event is pending that its save can see.** This concerns a context that also uses
  `Gloaming.EventReactions`, which
  [doesn't support context factories](../Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md#one-instance-of-the-context).
  The stores need one, so this is what happens and not a supported combination. With the scoped factory of the
  examples, the save of a write sees the events raised through the operation's `IEventSink`, and those in the buffers
  that it collects through `CollectSources`, such as the buffer of a scoped object that your code and the source share.
  While one waits, a write that isn't cancelled throws `InvalidOperationException` and stores nothing. To handle the
  event, begin a transaction on `db` and save `db` in it; without an open transaction that save is refused too. An
  event of an entity that only `db` tracks, from `CollectFrom`, is not seen by the store's own context: the write goes
  through, and the event waits for your save.
- **Rows are only added.** The [save
  guard](../Gloaming.EntityFrameworkCore/README.md#partitioned-records-for-capability-authors) refuses to change or
  delete one through the change tracker, and to insert one for another partition. SQL, bulk writes and privileged
  logins go around it, so give the application's login only `SELECT` and `INSERT` on the tables. Nothing deletes rows
  by itself; [how long they stay](#removing-old-rows) is yours to decide. `recorded_at` holds when a row was written,
  in UTC, by the clock of the application: pass a `timeProvider` for another one than the system's.
- **After a failed save, commit or rollback, start again from committed state.** Throw away the context, the session
  and the workflow run, and rebuild them from the checkpoint or session that you committed last. The stores undo no
  state in memory, retry nothing, recognize no repeated call and don't make a model's or a tool's effect happen
  exactly once.

### Keys

The partition, conversation, agent and session keys are your strings. They are not blank, have at most 200
characters, hold no character below U+0020 (such as a tab or a line break) and no unpaired surrogate, and don't end in
a space. A store refuses another key with an `ArgumentException` that names the parameter. **They grant no access:**
check first that the caller may use the partition and the conversation.

- The database compares them. SQL Server's default collation ignores case, so two keys that differ only there read each
  other's rows, and a [removal](#removing-old-rows) deletes those of both
  ([database support](../../docs/compatibility.md#database-support)). Collations other than the databases' defaults are
  untested.
- The store checks the keys you supply. It does not check the keys of rows that the database
  matches. On SQL Server, a read for `demo` can also find rows stored under `demo ` because
  `=` ignores trailing spaces under every collation.
- The mapping limits key columns to 200 UTF-16 code units, except on SQLite, where EF declares no length.
  SQL Server allows 900 bytes in a clustered primary key. Two keys of 256 units take 1,024 bytes
  before the ID. Two of 200 leave 100 bytes for the ID.
- The primary keys are named `pk_<table>` and the checkpoint index `ix_<table>_sequence`.
  The mappings count UTF-8 bytes against EF's identifier limit, even on SQL Server.
  History table names can take 60 bytes on PostgreSQL, 125 on SQL Server and 32,764 on SQLite.
  Checkpoint table names can take 51, 116 and 32,755 bytes respectively.
- Under a PostgreSQL row security policy on `partition_key`, the partition key must be exactly the value of the
  tenant setting. With another spelling, a write is refused, and a read finds nothing and doesn't say why
  ([policy-only tables](../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#policy-only-tables)).

## Removing old rows

Every turn adds full copies, and nothing deletes them by itself. Each store has an operation that a job of yours
calls:
[`AgentHistoryRetention.DeleteBatchAsync`](Gloaming.Agents.EntityFrameworkCore/README.md#removing-old-snapshots) and
[`AgentCheckpointRetention.DeleteBatchAsync`](Gloaming.Agents.Workflows.EntityFrameworkCore/README.md#removing-old-checkpoints).
Call them for one conversation, in a transaction that you begin and commit. This is the whole job for a conversation
whose workflow waits at one checkpoint:

```csharp
int deleted;
do
{
    await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
    await LockConversationAsync(db, conversationKey, cancellationToken); // The lock of your turns
    var row = await db.Conversations.SingleAsync(x => x.Key == conversationKey, cancellationToken);
    var current = new CheckpointInfo(row.SessionId, row.CheckpointId);
    var state = await checkpoints.Open(partitionKey, conversationKey, cancellationToken: cancellationToken)
        .RetrieveCheckpointAsync(current.SessionId, current);

    deleted = Math.Max(
        await AgentCheckpointRetention.DeleteBatchAsync(
            db, partitionKey, conversationKey, [current],
            keepNewest: 1, recordedBefore, batchSize: 100, cancellationToken),
        await AgentHistoryRetention.DeleteBatchAsync(
            db, partitionKey, conversationKey, AgentHistoryRetention.ReadSnapshotIds(state),
            keepNewest: 1, recordedBefore, batchSize: 100, cancellationToken));
    await transaction.CommitAsync(cancellationToken);
    db.ChangeTracker.Clear();
}
while (deleted == 100);
```

### What is deleted

A row goes only when all three are true: it was recorded before your cutoff, its session has at least `keepNewest`
newer rows, and you don't name it. A batch takes the oldest rows first, at most `batchSize`, from 1 to 1000. A row
exactly at the cutoff stays. A cutoff in the future isn't refused. `keepNewest` is at least 1.

### Name what can still continue

**Name every row that somebody can still continue from, however new it is.** It need not be among the newest: a turn
that failed, or whose outcome you lost, leaves newer rows behind, and a person can answer a request months later.
These refer to a row:

| What refers to it | What you name |
| --- | --- |
| The current checkpoint in your own row, and each `PendingWorkflowRequest` that waits for an answer | That checkpoint |
| A checkpoint that you name. It holds the sessions of its workflow's agents, and of a nested workflow's | The snapshots that `ReadSnapshotIds` finds in the checkpoint's JSON |
| A serialized agent session that you keep | The snapshots that `ReadSnapshotIds` finds in the session |
| A session or a checkpoint that holds [only a reference to another checkpoint](#a-workflow-hosted-as-an-agent) | That checkpoint, and what it refers to in turn |
| An earlier checkpoint or session to which a user can go back | The same, for each of them |

- **A checkpoint that stays only because it is among the newest can have lost its snapshot.** To resume such a one
  too, name its snapshots as well.
- **The parent of a row isn't needed.** Each row is a full copy. `parent_id` can name a row that is gone.
- **Hold the lock or the lease of your turns** from reading what is current until you commit. Otherwise a turn can
  make another row current in between, or still need a row that the removal deletes.
- **Read what is current from a view that was taken after you got the lock.** On PostgreSQL, a transaction at
  `RepeatableRead` or `Serializable` that waits for the lock keeps its view from before the wait. It reads what was
  current then, and can delete what a turn has made current since. Use `ReadCommitted`, as the example does, or take
  the lock before the transaction begins.

#### A workflow hosted as an agent

With `AsAIAgent`, MAF runs a workflow as an agent. If you give that agent a checkpoint store of its own, such as
`EfCheckpointStore`, its serialized session holds only a reference to a checkpoint. **`ReadSnapshotIds` returns an
empty list for it, and the removals then delete what the session needs, without an error.**

- **For such a session,** name the checkpoint that it refers to. Load that one too, and name its snapshots. MAF gives
  you the reference as `session.GetService<WorkflowSessionCheckpointRecovery>()?.CurrentCheckpoint`, a type that it
  marks as experimental (`MAAI001`). Store it beside the session after each run.
- **For an outer workflow with such an agent,** the outer checkpoint holds the reference, and MAF has no public way to
  read it. Give the hosted workflow no store of its own. Its checkpoints are then inside the session and the outer
  checkpoint, where `ReadSnapshotIds` finds the snapshots. Otherwise don't run the removals for that conversation,
  unless you can name those rows.

### What happens afterwards

| A late call | Result |
| --- | --- |
| Resume or read a removed checkpoint, or write one under it as the parent | `KeyNotFoundException`, before the workflow runs |
| Run a session whose snapshot was removed | `InvalidOperationException`, before the model is called |
| Resume a checkpoint whose agent's snapshot was removed | `WorkflowTurnFailedException`, with that `InvalidOperationException` as its base exception |

It never falls back to another row.

### Running it

- **The caller's transaction is required.** Without one, beside an ambient `TransactionScope` and in a transaction
  that reads uncommitted rows, the call throws `InvalidOperationException` before a command runs. The last kind could
  count a row that rolls back later among the newest.
- **A removal waits for a row that another transaction holds,** such as a second removal of the same conversation. It
  doesn't pass the row, as the retention of Messaging does on PostgreSQL and SQL Server. A cancellation or the command
  timeout ends the wait; on SQLite only the timeout does. On SQL Server with `READ_COMMITTED_SNAPSHOT` off, it also
  waits for a turn of the conversation that has written in an open transaction. After a failure, roll back and run the
  job again.
- **It is a query and one `DELETE` statement.** The query reads the keys and times of all rows of the conversation,
  and no messages or payloads. The statement doesn't go through `SaveChanges`, so no save guard runs, and `db` keeps
  what it already tracks. If rows of your own refer to these rows, your foreign keys decide what happens to them.
- **Give the job a login of its own,** with `SELECT` and `DELETE` on the two tables, and what it needs on your own.
  Under PostgreSQL row security it needs policies for both that admit the same rows.
- **To remove a whole conversation,** delete its rows yourself. The newest rows of each session otherwise stay.

## Not supported

- A schedule for the removal of old rows, and an export of them.
- Histories stored as differences. Every snapshot and checkpoint is a full copy.
- Background or durable execution of workflows, scheduling and automatic retries.
- Conversion of rows that another version of MAF or of your types wrote; see
  [stored agent data](../../docs/compatibility.md#native-history-and-checkpoint-guarantees).
