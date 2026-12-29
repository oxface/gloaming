# Gloaming

Gloaming is a set of .NET libraries for durable messages, retried commands, event sourcing, auditing,
multi-tenant data and the stored state of AI agents.

It is a library, not a framework: a package is something that your code calls. A package that stores
something takes your connection or your EF Core context, writes its rows in the transaction that you began,
and leaves the commit to you. A few operations commit by themselves;
[one section](docs/adr/0051-persistence-model.md#operations-that-own-a-transaction) names them. Your application
keeps its host, its composition, its database migrations, its message broker and its deployment. No package
brings a runtime, a bus or a base application, and nothing runs unless you call or install it.

## How it differs

**From a framework that owns the host and the message pipeline.** Such a framework receives the
messages and calls your handlers, and it can also open a transaction around them and set up the broker. You
write less, and your handlers and startup follow its conventions. With Gloaming you wire more yourself: the
registrations of each module, the migrations with Gloaming's tables, the publisher and the receiver for your
broker, and the process that runs them. In return that code is ordinary code in your repository, and you can
adopt one part without the rest. If you would rather not make these decisions, a framework fits better.

**From writing it yourself.** A first outbox is one table and one loop. The work comes later: two workers
that take the same message, a process that stops between publishing and recording it, a message that fails
every time. The packages have code for these cases, tested on
[real databases](docs/compatibility.md#database-support). The cost is a dependency whose API and tables
[can change](docs/compatibility.md#pre-10-versions) in a minor release before 1.0.

## A first outbox

An order and a message about it, stored in one EF Core transaction and dispatched afterwards. The database
is SQLite here; [PostgreSQL](src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md) and
[SQL Server](src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md) have the same two classes, named
`Postgres…` and `SqlServer…`.

```csharp
var outbox = new SqliteOutbox<ShopDbContext>(outboxTable);
var order = new Order { Id = Guid.NewGuid(), Quantity = 3 };
var message = OutgoingMessage.FromPayload(
    messageId: Guid.NewGuid(),
    routeKey: "orders",
    messageName: "order-placed",
    schemaVersion: 1,
    payload: new { order.Id, order.Quantity },
    serializerOptions: JsonSerializerOptions.Web
);

// Your transaction: the order and its message are committed together, or neither is.
await using (var transaction = await database.Database.BeginTransactionAsync())
{
    database.Add(order);
    await database.SaveChangesAsync();
    await outbox.EnqueueAsync(transaction.GetDbTransaction(), message);
    await transaction.CommitAsync();
}

// Later, usually in a worker: claim one message, call your publisher, record the outcome.
var dispatcher = new SqliteOutboxDispatcher<ShopDbContext>(
    outboxTable,
    new ConsolePublisher(),
    new OutboxDispatchOptions()
);
await using var connection = new SqliteConnection(connectionString);
await connection.OpenAsync();
OutboxDispatchResult result = await dispatcher.DispatchAsync(connection, batchSize: 1);
```

`Order`, `ShopDbContext` and `ConsolePublisher` are your code; the publisher is where your broker client
goes. If something fails before the commit, neither the order nor the message is stored. A committed message
is published at least once, as long as you keep dispatching, the broker accepts it and its row stays in the
table. It can be published more than once, so a receiver must expect repeats.

**[The complete program](src/Gloaming.Messaging/samples/FirstOutbox/README.md)** adds the table and the
publisher, and says how to run it from this repository or from an empty project. It needs the .NET 11 SDK
and no server.

## Packages

This page describes `main`, which can be ahead of the latest release: a package named here may not be in it
yet. The README of a release is at its tag, `gloaming-v<version>`.

A family is a folder of related packages, and its README says which one to install. The packages that store
something work on PostgreSQL, SQL Server and SQLite, but not every feature is on all three:
[database support](docs/compatibility.md#database-support) has the differences.

| Family | What it is for |
| --- | --- |
| [Messaging](src/Gloaming.Messaging/README.md) | Durable messages between modules and services: a transactional outbox, an inbox that recognizes a repeated delivery while it keeps the first one, messages for a later time, and workflows that continue on a reply. RabbitMQ and Kafka have a package each that maps a message; publishing and receiving are your code on every transport. |
| [CommandReceipts](src/Gloaming.CommandReceipts/README.md) | A command that is sent again with the same ID and input gets its first result back instead of running twice, for as long as you keep its receipt: a row that is stored in the transaction of the work. |
| [EventSourcing](src/Gloaming.EventSourcing/README.md) | Aggregates that are stored as their events, and a feed of a module's committed events for its projections. The feed is on PostgreSQL and SQLite. |
| [Events](src/Gloaming.Events/README.md) | Two tools for stored events, usable without the event store: JSON under names and versions that you register, and a check that a range of events is complete and in order. |
| [EventReactions](src/Gloaming.EventReactions/README.md) | Events that your objects raise, and reactions that handle them before the same transaction commits. |
| [Auditing](src/Gloaming.Auditing/README.md) | A record of who did what to which subject, written in the transaction of the change that it describes. |
| [Tenancy](src/Gloaming.Tenancy/README.md) | The tenant that an operation works in, and what keeps the data of tenants apart: an HTTP middleware, an EF Core filter with a save guard for the entities that you declare, and PostgreSQL row security for the tables that you select. |
| [ActorIdentity](src/Gloaming.ActorIdentity/README.md) | Who performs an operation, and optionally who caused it. |
| [Agents](src/Gloaming.Agents/README.md) | Chat history and workflow checkpoints of the Microsoft Agent Framework in your own EF Core context, and a runner that takes a workflow one turn at a time. |
| [Conversations](src/Gloaming.Conversations/README.md) | What the users of an application see of a conversation, as an ordered transcript, apart from what an agent works from. |
| [Evaluations](src/Gloaming.Evaluations/README.md) | One set of cases and checks, run against several implementations, with a report of what each of them did. |
| [AdoNet](src/Gloaming.AdoNet/README.md) | What Gloaming's storage packages share about ADO.NET calls and SQL names. They report a cancelled call as the caller's cancellation, read every row, check the caller's transaction and enforce identifier limits. They reproduce PostgreSQL's default names and give SQL Server constraints explicit names. The packages that need AdoNet bring it, and storage of your own can use it. |
| [EntityFrameworkCore](src/Gloaming.EntityFrameworkCore/README.md) | The save coordinator: one EF Core interceptor per context, through which Tenancy, Auditing, EventReactions, Agents and Conversations check, or add to, what a context saves. Their EF Core packages bring it. |
| [Json](src/Gloaming.Json/README.md) | One fixed rule for JSON values and identity text, so that an accepted value can be stored and read back on every supported database. Messaging, EventSourcing and Auditing apply it themselves. |
| [StorageVerification](src/Gloaming.StorageVerification/README.md) | One call that compares the live tables of the Messaging and CommandReceipts stores that you register, and tenant row security on PostgreSQL, with what this version of Gloaming needs. |

## Install

The packages target .NET 11, and each release publishes its packages on
[NuGet.org](https://www.nuget.org/packages?q=Gloaming). Pin one version for all that you use:

<!-- x-release-please-start-version -->

```sh
dotnet add package Gloaming.ActorIdentity --version 0.3.0
```

<!-- x-release-please-end -->

[Package compatibility](docs/compatibility.md) lists what each package needs, the
[changelog](CHANGELOG.md) the changes of each release, and [Upgrading](docs/upgrading.md) the steps.

[Modular monolith patterns](modular-monolith-patterns/README.md) are documents, written for a coding agent
and readable by a person, on structuring an application of several modules that uses Gloaming.

## Samples

| Sample | What it shows |
| --- | --- |
| [FirstOutbox](src/Gloaming.Messaging/samples/FirstOutbox/README.md) | The program above |
| [Delivery](src/Gloaming.Messaging/samples/Delivery/README.md) | An HTTP producer and a worker with a role for each step, over PostgreSQL and RabbitMQ |
| [Dapper](src/Gloaming.Messaging/samples/Dapper/) | A module that sends and receives messages with Dapper and without EF Core. It has no program to run; the tests of the PostgreSQL package use it |
| [PersistenceDemo](src/Gloaming.Tenancy/samples/PersistenceDemo/README.md) | Two modules in one PostgreSQL database, with a tenant filter and save guard |
| [AgentPersistenceDemo](src/Gloaming.Agents/samples/AgentPersistenceDemo/README.md) | A document that an agent workflow proposes and refines, rebuilt from the database between the steps |
| [WorkflowEvaluationDemo](src/Gloaming.Evaluations/samples/WorkflowEvaluationDemo/README.md) | One evaluation set against a workflow, an agent and recorded results |
| [Wholesale](samples/Wholesale/README.md) | The reference application: three modules, an API and a worker that use the families together. It is a worked sample, not a template |

## Develop

[Development](docs/development.md) has the prerequisites, the build and the test commands, and
[the documentation index](docs/README.md) lists the rest. Start a report or a proposal in an issue
([Contributing](CONTRIBUTING.md)); report a vulnerability [privately](SECURITY.md).
