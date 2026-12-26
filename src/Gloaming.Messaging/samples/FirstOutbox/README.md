# First outbox

A console program that saves an order with EF Core and enqueues a message about it in the same
transaction, then dispatches the message to a publisher that writes it to the console. It needs the
.NET 11 SDK and, because it uses SQLite, no server.

| File | What it holds |
| --- | --- |
| [Program.cs](Program.cs) | The database and the outbox table, then the enqueue and the dispatch |
| [Order.cs](Order.cs), [ShopDbContext.cs](ShopDbContext.cs) | An ordinary EF Core entity and its context |
| [ConsolePublisher.cs](ConsolePublisher.cs) | The publisher, where your broker client goes |

Run it from the repository root:

```bash
dotnet run --project src/Gloaming.Messaging/samples/FirstOutbox/Messaging.FirstOutbox.csproj
```

It prints the message, with an ID of its own in each run, and the result of the dispatch:

```text
orders: order-placed {"id":"be505321-9fd5-46bb-9d07-8577e768a593","quantity":3}
Published
```

To start from an empty project, create it, add two packages, and copy the four `.cs` files over it. The
Gloaming package comes from the latest release, and `main` can be ahead of it: if the package or a method is
missing there, run the program from the repository instead.

```bash
dotnet new console --name Shop
cd Shop
dotnet add package Gloaming.Messaging.Sqlite
dotnet add package Microsoft.EntityFrameworkCore.Sqlite
```

## What an application does differently

- **The table** comes from [a migration of its own](../../Gloaming.Messaging.Sqlite/README.md#tables), with
  the text that `CreateOutboxTableSql` returns or through the
  [EF mapping](../../Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md).
- **Dispatch** runs again and again, usually in another process: in a loop that you write, or in the
  [hosted worker](../../Gloaming.Messaging.Hosting/README.md).
- **A receiver** expects the same message more than once. The [inbox](../../docs/inbox.md) recognizes a
  repeat for as long as it keeps the first delivery.
- **Another database** has its own package with the same operations,
  [PostgreSQL](../../Gloaming.Messaging.Postgres/README.md) or
  [SQL Server](../../Gloaming.Messaging.SqlServer/README.md). SQLite has
  [limits](../../Gloaming.Messaging.Sqlite/README.md#limits), because it has one writer per database.

The [outbox guide](../../docs/outbox.md) has the rules for the transaction, the lease and the publisher.
