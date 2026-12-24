# Gloaming.StorageVerification

The comparison of live storage with what a Gloaming version needs. Gloaming's storage packages use
it; an application does not call it. You get these packages transitively, for example with
[`Gloaming.Messaging.Postgres`](../Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#verifying-the-tables),
and call that package's `Verify…TableAsync` methods.

| Package | Contents |
| --- | --- |
| `Gloaming.StorageVerification` | `IStorageVerification`; `StorageVerifications`, which runs verifications and writes the one message; `TableVerification`, the abstract base that holds the sequence, the comparison and its wording |
| `Gloaming.StorageVerification.Postgres` | `PostgresTableVerification`, which reads PostgreSQL's catalog |
| `Gloaming.StorageVerification.SqlServer` | `SqlServerTableVerification`, which reads SQL Server's catalog |
| `Gloaming.StorageVerification.Sqlite` | `SqliteTableVerification`, which reads SQLite's catalog and the statements it stores |

They are separate packages because storage packages of different families need the same comparison and
share no other package. They reference no other Gloaming family, no EF and no database driver: the
caller's connection supplies the driver. Their types are in `StorageAuthoring` namespaces. They are
not extension points for other libraries, and can change in any release together with Gloaming's
storage packages.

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
difference, it throws one `InvalidOperationException` that lists all of them, one per line. A
verification that can't run, such as one whose login lacks a right, ends the call at once with its own
message, because it has found nothing.
