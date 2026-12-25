# Gloaming.StorageVerification

The comparison of live storage with what a Gloaming version needs, and the
[one call](#verify-everything-that-is-registered) that makes it for everything an application
registered. You get these packages transitively, for example with
[`Gloaming.Messaging.Postgres`](../Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#verifying-the-tables),
whose `Verify…TableAsync` methods use them for one table.

| Package | Contents |
| --- | --- |
| `Gloaming.StorageVerification` | `VerifyGloamingStorageAsync`, for applications. For storage packages: `IStorageVerification`; `StorageVerifications`, which runs verifications and writes the one message; `TableVerification`, the abstract base that holds the sequence, the comparison and its wording |
| `Gloaming.StorageVerification.Postgres` | `PostgresTableVerification`, which reads PostgreSQL's catalog |
| `Gloaming.StorageVerification.SqlServer` | `SqlServerTableVerification`, which reads SQL Server's catalog |
| `Gloaming.StorageVerification.Sqlite` | `SqliteTableVerification`, which reads SQLite's catalog and the statements it stores |

They are separate packages because storage packages of different families need the same comparison and
share no other package. They reference no other Gloaming family, no EF and no database driver: the
caller's connection supplies the driver. The types for storage packages are in `StorageAuthoring`
namespaces. They are not extension points for other libraries, and can change in any release together
with Gloaming's storage packages.

## Verify everything that is registered

Each registration method of a storage package that takes a table records that table under its store
key. One call compares all of them with what this version of Gloaming needs:

```csharp
using Gloaming.StorageVerification;

services.AddPostgresOutbox<SalesDbContext>(new("sales", "outbox"));
services.AddPostgresInbox<SalesDbContext>(new("sales", "inbox"));

await using var connection = await salesDataSource.OpenConnectionAsync(cancellationToken);
var verified = await app.Services.VerifyGloamingStorageAsync<SalesDbContext>(connection, cancellationToken);
// inbox table sales.inbox, outbox table sales.outbox
```

Without the type argument, the call verifies the tables of every store key. Use that form when all
modules share one database and one login. Otherwise make one call for each module, on its own
connection, as the [Wholesale worker](../../samples/Wholesale/Worker/WorkerStorage.cs) does.

Nothing makes this call for you. Make it in a test that runs your migrations, in a deployment step
after them, or at startup, before the workers start. A host verifies what that host registers, so an
API and a worker each make their own call.

- **Something differs:** the call goes on to the next table, and then throws one
  `InvalidOperationException` with a line for each difference. The lines are in the order of the names,
  so those of one table stand together.
- **Nothing is registered** under the key: `InvalidOperationException`, because the key is probably
  wrong.
- **A verification can't run**, because of a missing right or a lost connection: the call ends at once
  with that failure.
- **Nothing differs:** it returns the name of each table once, in ordinal order. Assert that list in a
  test, so that you notice a table that was never registered. Two different tables with an equal name,
  such as `c` in schema `a.b` and `b.c` in schema `a`, give one entry in the list, and an equal
  difference in both gives one line.

Several registrations can name one table, such as those of the outbox, its dispatcher and its dead
letters. The call then compares the table once for each and reports it once.

### What it doesn't cover

- **A store that you construct yourself.** Nothing records it, and its table is absent from the
  returned names. Verify the table with the storage package's own method, on the same connection:

  ```csharp
  await PostgresMessagingSchema.VerifyOutboxTableAsync(connection, outboxTable, cancellationToken);
  ```

- **Tables in your own EF model**, such as audit entries, events and agent history. You may rename
  them, so only your model says what is right. EF Core has two checks for it:
  `Database.HasPendingModelChanges()` in a test finds a model change without a migration, and
  `Database.GetPendingMigrationsAsync()` at deployment finds a migration that was not applied. Neither
  looks at the live tables, so neither sees a change made by hand, such as a dropped index.
- **Families other than Messaging**, such as command receipts and row security. Nothing records their
  storage.

### What it needs

The connection is open and has no transaction, whether begun through the driver or with SQL text, and
no ambient transaction is current. The call itself checks none of this. Each verification does, before
it creates anything, and refuses with `InvalidOperationException`. Use the login that the application
runs with:

| Database | The login needs |
| --- | --- |
| PostgreSQL | `TEMPORARY` on the database, which every role has by default, and a connection that can write. No `CREATE` on a schema and no right on the tables |
| SQL Server | `VIEW DEFINITION` on each table, which a restricted login often lacks |
| SQLite | Nothing. A file opened read-only works, but `PRAGMA query_only` doesn't |

The registrations are keyed services of the platform's dependency injection. A container that replaces
the platform's must support keyed services, and for the form without a type argument also
`GetKeyedServices` with `KeyedService.AnyKey`, which returns the services of every key. The call is
tested with the platform's container only. A container that doesn't know `AnyKey` and returns nothing
for it fails the call as if nothing were registered.

## How a table is verified

A storage package gives its DDL text, written for a temporary table. The verification begins a
transaction, creates the temporary table, reads both tables from the catalog, compares them and rolls
back. So the DDL text is the only description of a table, and nothing is left behind.

```csharp
var verification = new PostgresTableVerification(
    "outbox", table.Schema, table.Name,
    CreateOutboxTableSql(new StorageTable(PostgresTableVerification.ExpectedSchema, "expected")),
    expectedTable: "expected")
{
    TightenableColumns = ["tenant_key"], // The application may make this column NOT NULL.
};
await StorageVerifications.VerifyAsync([verification], connection, cancellationToken);
```

It refuses a connection that has a transaction, so the rollback never ends the caller's work.

It looks from the DDL text to the live table. It reports what the text has and the table lacks or has
differently. Of what the table has in addition, it reports only a column that is `NOT NULL` without a
default, because the stores' inserts leave it out.
The [PostgreSQL](../Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#verifying-the-tables),
[SQL Server](../Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#verifying-the-tables) and
[SQLite](../Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#verifying-the-tables) pages of
Messaging list what is reported, accepted and not seen on each database, and what the login needs.

`StorageVerifications.VerifyAsync` runs each verification in turn on one connection. When any finds a
difference, it throws one `InvalidOperationException` that lists all of them, one per line. It runs a
verification also when an earlier one had the same name, because a name doesn't always identify one:
table `c` in schema `a.b` and table `b.c` in schema `a` share theirs. A verification that can't run,
such as one whose login lacks a right, ends the call at once with its own message, because it has
found nothing.
