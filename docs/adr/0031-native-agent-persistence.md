# 0031: Persistence of MAF state and visible conversations

Date: 2026-10-29. Status: Implemented.

## Context

An application that runs agents of the Microsoft Agent Framework (MAF) must continue a conversation in
another process, resume a workflow from a checkpoint and show its users what happened. Checkpoints, the
history that the model works from and the entries that users see have different lifetimes and readers. MAF
owns the form of its sessions and checkpoints, which doesn't fit Gloaming's
[durable continuations](0014-bounded-durable-continuations.md).

## Decision

**Gloaming stores MAF's own state and doesn't adapt it.** There are three separate stores, each mapped in the
consumer's own context and schema: the agent's history, the workflow's checkpoints and the visible
transcript. The lifecycle helpers for workflows need no EF, the history needs no workflow package, and the
transcript references no MAF.

**Every snapshot is a full, immutable copy.** A checkpoint can therefore refer to exactly the context that it
had, and restoring an earlier branch never loads later messages. The cost is storage. A row that a failed
turn left behind is unreferenced and harmless, because the consumer's own row says which checkpoint is
current. JSON is stored as text, because MAF expects the order of its metadata to be kept.

**Each store saves only its own rows, through a short-lived context** from the consumer's
`IDbContextFactory`, on the caller's connection and in its current transaction. Each write is one save of one
row; a transcript that keeps heads, as described below, saves the head together with the entry. The store
neither commits that transaction nor saves the caller's own changes. The transcript requires the caller's
transaction. The history and the checkpoints also work without one: a turn then holds no transaction and no
row locks across the calls to a model, and the consumer serializes turns with a lock or a lease that outlives
one save.

**One save guard covers all three.** Their records share the partition rule and the key rule, which are
public in `Gloaming.EntityFrameworkCore`
([0049](0049-package-boundaries-without-friend-access.md)), so a context accepts one partition for all of
them, through one registration.

**A transcript whose application removes entries also stores the head of each conversation,** the highest
sequence that it has used. An append takes the next number and relies on a unique index to refuse a used one.
The index can't do that once the entry is removed: an append that works from an older view, or that overlaps
with others, would store its entry before newer ones, where a reader that is past them never sees it. So each
append also writes the head, in the same save as its entry and on the condition that the head still has the
value that was read. A late append then meets a changed row, whatever was removed, and is refused. EF
expresses this without SQL for one database.

- **The table is optional.** An application that removes nothing needs no migration, no right and no second
  write. The removal refuses to run when the model of its context doesn't map the heads. It can't see other
  contexts and hosts, so the application makes sure that
  [every append keeps to the conditions](../../src/Gloaming.Conversations/Gloaming.Conversations.EntityFrameworkCore/README.md#removing-old-entries):
  all contexts that append share one table of heads, no query filter or row security policy hides the head or
  the highest stored entry from them, and a refused append is rolled back.
- **The head is outside the save guard,** because it is the one row of these stores that changes. The
  application's login needs `UPDATE` on it, and the entries stay insert-only for that login.
- **The removal leaves the heads alone** and keeps the last entry of each conversation, from which an append
  creates a head that is missing. Its login needs no right on the heads.
- **The application decides about the head when it removes a whole conversation.** If it keeps an up-to-date
  head, the numbering continues. If it deletes the head too, the numbering starts at 1 again.

Rejected: a lock, or a record of how far a conversation was removed, because an append with an older view on
PostgreSQL still takes the used number; a stub for each removed entry, because rows would never go away;
numbers from a database sequence, because a lower one can be committed after a higher one; and heads for
every transcript, because applications that remove nothing would need the table too.

**Old snapshots and checkpoints are removed by an operation that the application calls.** It works on one
conversation, because only the application knows what can still continue there: it names those rows, and holds
the lock of its turns meanwhile. The newest rows of each session stay as well.

- **Checkpoints have no heads.** A write that works from an older view can take the sequence of a removed
  checkpoint. That needs a transaction that stays open for half the age of what is removed, so the
  minimum age in the [package's guide](../../src/Gloaming.Agents/Gloaming.Agents.Workflows.EntityFrameworkCore/README.md)
  excludes it, and nothing would be lost: a checkpoint is found by its ID, and no reader pages through them
  with a cursor. A table of heads was rejected, because every step of a workflow would write a second row.
- **The removal waits for a row that another transaction holds.** Passing it takes SQL for one database, which
  these packages don't have, and hardly anything holds a row that is only inserted.
- **References to checkpoints are left to the application.** A workflow that is hosted as an agent with a
  checkpoint store of its own keeps only such a reference in its session. The package doesn't look for it,
  because its form is MAF's: after a change of the form, a method that reads it would find nothing and say
  nothing. The guide says what to name.

**A snapshot and a checkpoint have a size budget**, 8 MiB unless the consumer sets another. A reducer bounds
the number of messages and not their size, and none is required. The check comes after the model has
answered, so a small default would refuse turns whose input the consumer had accepted; 8 MiB admits the
largest histories and checkpoints measured with a consumer, with room to spare. Reading doesn't measure, so
a lower budget leaves stored rows readable.

## Consequences

- The budget bounds one copy and not a conversation. A schedule for the removal, quotas, and histories stored
  as differences are not covered.
- An application that starts to keep heads pauses all appends once before its first removal: after the last
  host without the heads has stopped, every open transaction that can append ends, on the new hosts too, before
  appends start again. An append without the mapping leaves the head as it was, so a transaction that read
  before it could still take a removed number.
- The heads refuse an append and don't make it wait for its turn. The caller still lets one append to a
  conversation run at a time.
- State in memory is discarded after a rollback. Calls to models and tools can't be rolled back, and nothing
  makes them happen exactly once.
- Gloaming adds no agent runtime, graph language, scheduler, choice of a model provider, authorization or
  automatic retry. The types and versions of visible entries are the module's.

The [Agents](../../src/Gloaming.Agents/README.md) and
[Conversations](../../src/Gloaming.Conversations/README.md) families state the rules of a write, the keys and
the limits.
