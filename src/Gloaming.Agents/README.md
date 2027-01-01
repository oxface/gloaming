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
- **Rows are only added.** The [save guard](../Gloaming.EntityFrameworkCore/README.md#partitioned-records-for-capability-authors)
  refuses to change or delete one through the change tracker, and to insert one for another partition. SQL, bulk
  writes and privileged logins go around it, so give the application's login only `SELECT` and `INSERT` on the
  tables. The stores delete nothing; how long rows stay is yours to decide. `recorded_at` holds when a row was
  written, in UTC, by the clock of the application: pass a `timeProvider` for another one than the system's.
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
  other's rows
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

## Not supported

- Pruning, and histories stored as differences. Every snapshot and checkpoint is a full copy.
- Background or durable execution of workflows, scheduling and automatic retries.
- Conversion of rows that another version of MAF or of your types wrote; see
  [stored agent data](../../docs/compatibility.md#native-history-and-checkpoint-guarantees).
