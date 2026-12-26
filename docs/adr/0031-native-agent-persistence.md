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

**Each store saves its one row through a short-lived context** from the consumer's `IDbContextFactory`, on
the caller's connection and in its current transaction. It neither commits that transaction nor saves the
caller's own changes. The transcript requires the caller's transaction. The history and the checkpoints also
work without one: a turn then holds no transaction and no row locks across the calls to a model, and the
consumer serializes turns with a lock or a lease that outlives one save.

**One save guard covers all three.** Their records share the partition rule and the key bound, which are
public in `Gloaming.EntityFrameworkCore`
([0049](0049-package-boundaries-without-friend-access.md)), so a context accepts one partition for all of
them, through one registration.

**A snapshot and a checkpoint have a size budget**, 8 MiB unless the consumer sets another. A reducer bounds
the number of messages and not their size, and none is required. The check comes after the model has
answered, so a small default would refuse turns whose input the consumer had accepted; 8 MiB admits the
largest histories and checkpoints measured with a consumer, with room to spare. Reading doesn't measure, so
a lower budget leaves stored rows readable.

## Consequences

- The budget bounds one copy and not a conversation. Pruning, quotas and histories stored as differences are
  not covered.
- State in memory is discarded after a rollback. Calls to models and tools can't be rolled back, and nothing
  makes them happen exactly once.
- Gloaming adds no agent runtime, graph language, scheduler, choice of a model provider, authorization or
  automatic retry. The types and versions of visible entries are the module's.

The [Agents](../../src/Gloaming.Agents/README.md) and
[Conversations](../../src/Gloaming.Conversations/README.md) families state the rules of a write, the keys and
the limits.
