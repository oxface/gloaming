# Gloaming.CommandReceipts.SqlServer

The SQL Server store for command receipts, on the caller's Microsoft.Data.SqlClient transaction: a
retried command returns its first result instead of running again.

## When to use it

Your command does its work in a SQL Server transaction, through SqlClient, Dapper or EF Core, and a
retry must not run it twice. [When a receipt fits](../README.md#when-to-use-it) is the same on every
database.

## Install

```bash
dotnet add package Gloaming.CommandReceipts.SqlServer
```

It brings `Gloaming.CommandReceipts`, `Gloaming.AdoNet.SqlServer` and `Gloaming.StorageVerification.SqlServer`,
and not EF Core. It uses the base ADO.NET types and the driver of your connection, so your project references
`Microsoft.Data.SqlClient` itself.

## Example

```csharp
var receipts = new SqlServerCommandReceipts("orders", "command_results");
string ddl = receipts.CreateTableSql(); // copy into a migration you own

var stored = await receipts.AcquireAsync(transaction, key, input, cancellationToken);
```

Or [register the store](../README.md#registration) under a store key:

```csharp
services.AddSqlServerCommandReceipts<OrdersDbContext>("orders", "command_results");
```

## Guides

- [Gloaming.CommandReceipts](../README.md): the contract for every database, with a whole command, keys,
  failures, retention and deployment. This page adds what is specific to SQL Server.
- [Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer](../Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer/README.md):
  an EF application can map the table instead of copying the DDL, and EF writes the migrations.
- [Storage verification](../../Gloaming.StorageVerification/README.md): what the check of the table
  reports.

## The table

The schema and table names are quoted with brackets. Each must be nonblank, contain no NUL and
have at most 128 UTF-16 code units; the constructor rejects any other name with an `ArgumentException`
for that parameter. The DDL creates the table in an existing schema:

```sql
CREATE TABLE [orders].[command_results] (
    scope_key nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
    operation nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    operation_id uniqueidentifier NOT NULL,
    format_version int NOT NULL,
    input nvarchar(max) NOT NULL,
    result nvarchar(max) NOT NULL,
    retained_at datetimeoffset(7) NOT NULL CONSTRAINT [df_command_results_retained_at] DEFAULT SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00'),
    CONSTRAINT [pk_command_results] PRIMARY KEY (scope_key, operation, operation_id),
    CONSTRAINT [ck_command_results_format_version] CHECK (format_version > 0)
);
```

The key, the check and the default have names that hold the table's, so a later migration can drop one by name.
SQL Server allows a constraint name once per schema and at most 128 UTF-16 code units, so a long table name
is cut in them, and a `]` of the table's name is a `)` in them. Compare the names of two tables in one
schema with every `]` read as `)`, as the database compares names. If they are then equal, or share
their first 110 UTF-16 code units, the second `CREATE TABLE` fails with error 2714. If the cut splits a
surrogate pair in both names, one fewer common unit is enough. The verification accepts other
constraint names.

The binary collation keeps key equality ordinal; under a database's default case-insensitive
collation, `Tenant` and `tenant` would be one key. SQL Server ignores trailing spaces when it compares
text, under this collation too, which is why `CommandReceiptKey` rejects them.

[Verify the table](../README.md#verifying-the-table) after your migrations. The login needs
`VIEW DEFINITION` on the table, which a login with only SELECT and INSERT lacks. The verification
accepts a masked column, but with a mask on `input` or `result`, a login without `UNMASK` would compare
or return masked text.

## The transaction

Pass a transaction that is active and `ReadCommitted`, SqlClient's default: `AcquireAsync`
rejects any other isolation level with `InvalidOperationException`, because a `Snapshot` transaction
could read from before the previous holder's commit. Both settings of `READ_COMMITTED_SNAPSHOT` are
supported; with it on, the read after the lock uses a new statement snapshot.

Text parameters are declared `nvarchar(4000)`, or `nvarchar(max)` for a value longer than 4,000
characters, never with the value's own length, so keys, inputs and results of different lengths
reuse the read's and the insert's cached plans.

## V1 application lock

`AcquireAsync` calls `sp_getapplock` with `@LockMode = 'Exclusive'` and
`@LockOwner = 'Transaction'`, so the lock ends with the caller's transaction. A resource name has
at most 255 characters, so the resource is `Gloaming.CommandReceipts/v1/` followed by the
uppercase hex SHA-256 of the UTF-8 text `Gloaming.CommandReceipts/SqlServer/v1`, scope,
operation and the lowercase `D` GUID, each followed by one NUL; none of them can contain NUL.

Application locks belong to the connection's current database, and the resource leaves out the
schema and table. SQL Server resolves a table name through the database's collation and ignores
trailing spaces, so under a case-insensitive collation `[Results]`, `[results]` and `[Results ]` name
one table; a resource hashed from the spelling would give that table three locks and let two callers
execute one key. As a result, receipt tables in one database share one lock space: equal keys in
different tables wait for each other, which costs contention, never a missed lock. Reach the table from
the database that holds it, not through a synonym in another database, whose application locks are
separate.

The wait follows the session's `LOCK_TIMEOUT` and the command timeout. When `sp_getapplock` refuses the
lock (status -1 to -3 or -999: its timeout, a cancelled request or a deadlock victim), `AcquireAsync`
throws `InvalidOperationException` with that status. A command timeout surfaces as SqlClient's own
exception. When your own token is cancelled, you get `OperationCanceledException` instead, with
SqlClient's exception as the inner one. In every case the caller disposes the transaction.
