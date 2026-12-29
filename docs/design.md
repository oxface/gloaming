# Design

What holds between the library families: which family may reference which, what they deliberately don't
share, and who owns the transaction when several of them write in it.

The README of a family or package, listed in the [root README](../README.md#packages), has its own contract.
The [library design conventions](conventions/library-design.md) have the rules for a new capability, the
[decision records](adr/README.md) the reasons, and the
[modular monolith patterns](../modular-monolith-patterns/README.md) the structure of an application.

## Which family may reference which

Four families are shared. AdoNet and Json reference no other family; EntityFrameworkCore and
StorageVerification reference only AdoNet:

| Shared family | Referenced by |
| --- | --- |
| [AdoNet](../src/Gloaming.AdoNet/README.md) | The cores of CommandReceipts, EventSourcing and Messaging, the PostgreSQL and SQL Server stores and EF mappings of CommandReceipts and Messaging, the EF Core packages of Agents and Conversations, `Gloaming.Agents.Workflows`, `Gloaming.EntityFrameworkCore`, `Gloaming.StorageVerification` and the row security package of Tenancy, for what they share about ADO.NET calls and names |
| [Json](../src/Gloaming.Json/README.md) | Auditing, Conversations, EventSourcing and Messaging, for the rule or the size budget of stored JSON |
| [EntityFrameworkCore](../src/Gloaming.EntityFrameworkCore/README.md) | The EF Core packages of Agents, Auditing, Conversations, EventReactions, EventSourcing and Tenancy, and `Gloaming.Messaging.EntityFrameworkCore`; its SQLite package by the SQLite mappings of CommandReceipts and Messaging |
| [StorageVerification](../src/Gloaming.StorageVerification/README.md) | The storage packages of CommandReceipts and Messaging, and the row security package of Tenancy |

Two more references cross a family: Auditing uses `Gloaming.ActorIdentity`, because an entry names its
actor, and the event store on EF Core uses `Gloaming.Events.History` to check what it reads. Every other
combination is the application's. ActorIdentity and Tenancy don't know each other, event sourcing needs no
messaging, and only Agents and Evaluations bring an AI library. No package references a sample.
[`PackageDependencyTests`](../tests/Architecture.Tests/PackageDependencyTests.cs) holds the boundaries that
it lists. Code that packages share is
[public API of the lowest one that owns it](conventions/library-design.md#verify-the-contract).

## What the families don't share

- **The current tenant and actor.** Only
  [row security](../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md) reads the
  operation's tenant by itself. A message, an audit entry, a receipt and an agent's history take the keys that
  you pass, and such a key proves no right to work in that tenant.
- **Protection against repeats.** The [inbox](../src/Gloaming.Messaging/docs/inbox.md) recognizes one
  delivery by its subscription, producer and message ID, and a
  [command receipt](../src/Gloaming.CommandReceipts/README.md) one action by its key. The same action under a
  new message ID passes the inbox, so an action that must not run twice needs a receipt or a unique key of
  its own.
- **A unit of work.** There is no Gloaming transaction. Each operation takes the transaction of your driver,
  or the EF Core context that holds it.

## Operation and transaction ownership

Give each operation a scope of its own and set
[its actor and tenant](../src/Gloaming.Tenancy/README.md#actor-and-tenant-in-one-operation) before you call
anything that reads them. Then begin one transaction, pass it to every family that takes part, and commit it
yourself. [ADR 0051](adr/0051-persistence-model.md#operations-that-own-a-transaction) lists the operations
that begin their own instead. The families write in different ways:

| Family | When its rows are written |
| --- | --- |
| Messaging, CommandReceipts | At once, with SQL on the transaction that you pass |
| Auditing, EventSourcing on EF Core | When you save the context that they staged in. A rebuild saves the context itself, in your transaction |
| The committed feed of EventSourcing | A trigger writes an entry when an event's row is inserted, in the same transaction. A projection turn writes its checkpoint, and an activation the active generation, at once, with SQL on the transaction that you pass |
| Agents, Conversations | At once, through a context of their own on your context's connection and in its transaction. Without one, the agent stores commit each write and the transcript refuses it |
| EventReactions | It has no rows. With EF Core, the reactions run inside your save, before the save guards check the result |

- **Commit only when every write succeeded.** A message or a receipt is written at once, also when your context
  saves later. If you catch a failed save and commit anyway, it is stored without the change.
- **Begin at read committed on PostgreSQL and SQL Server.** It is the default of both and the only level that
  every operation accepts; receipts, inbox processing and others refuse the rest. On SQLite no operation
  requires a level.
- **Save guards and query filters see only what goes through EF Core.** They don't apply to the rows of
  Messaging and CommandReceipts. Database grants and PostgreSQL row security do. A context with row
  security sets
  [no tenant for the outbox dispatcher by default](../src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore/README.md#transactions-from-the-context),
  so a tenant policy on the outbox table then hides every message from it.
- **Two modules commit together only on one connection and transaction.** Otherwise the second one follows
  through the outbox and the inbox: later, and with a failure of its own that the first can't roll back.
- **After a failure, start again.** Roll back, dispose the scope, and run the whole decision from fresh
  state. When the outcome of a commit is unknown, find out what is stored first.
