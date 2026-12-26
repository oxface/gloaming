# Gloaming.CommandReceipts.SqlServer

Logical-command receipts on SQL Server over the caller's Microsoft.Data.SqlClient transaction. The
[family contract](../README.md) states the operation, identity, retention, authorization and
deployment obligations; this page adds what is specific to SQL Server. The package references only
`Gloaming.CommandReceipts` and `Gloaming.StorageVerification.SqlServer`: it uses the base ADO.NET
types, and the caller's `Microsoft.Data.SqlClient` connection supplies the driver, so your project
references SqlClient itself. It references no EF.

## Setup

```csharp
var receipts = new SqlServerCommandReceipts("orders", "command_results");
string ddl = receipts.CreateTableSql(); // copy into a migration you own
await receipts.VerifyTableAsync(connection, cancellationToken); // after the migration
```

Or [register the store](../README.md#registration) under a store key, and [verify its
table](../README.md#verifying-the-table) together with everything else registered there:

```csharp
services.AddSqlServerCommandReceipts<OrdersDbContext>("orders", "command_results");

await app.Services.VerifyGloamingStorageAsync<OrdersDbContext>(connection, cancellationToken);
```

Both verifications need `VIEW DEFINITION` on the table, which a login with only SELECT and INSERT
lacks. They accept a masked column, but with a mask on `input` or `result`, a login without
`UNMASK` would compare or return masked text.

Instead of copying the DDL, an EF application can map the table with the optional
[Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer](../Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer/README.md),
and EF writes the migrations.

The schema and table names are quoted with brackets. Each must be nonblank, contain no NUL and
have at most 128 characters; the constructor rejects any other name with an `ArgumentException`
for that parameter. The DDL creates the table in an existing schema:

```sql
CREATE TABLE [orders].[command_results] (
    scope_key nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
    operation nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    operation_id uniqueidentifier NOT NULL,
    format_version int NOT NULL,
    input nvarchar(max) NOT NULL,
    result nvarchar(max) NOT NULL,
    CONSTRAINT [pk_command_results] PRIMARY KEY (scope_key, operation, operation_id),
    CONSTRAINT [ck_command_results_format_version] CHECK (format_version > 0)
);
```

The key and the check have names that hold the table's, so a later migration can drop one by name.
SQL Server allows a constraint name once per schema and at most 128 characters, so a long table name
is cut in them. Two tables in one schema whose names differ only after 110 characters get equal
constraint names, and the second `CREATE TABLE` fails with error 2714. The verification accepts
other constraint names.

The binary collation keeps key equality ordinal; under a database's default case-insensitive
collation, `Tenant` and `tenant` would be one key. SQL Server still ignores trailing spaces
when it compares text, which is why `CommandReceiptKey` rejects them.

Pass a transaction that is active and `ReadCommitted`, SqlClient's default: `AcquireAsync`
rejects any other isolation level, because a `Snapshot` transaction could read from before the
previous holder's commit. Both settings of `READ_COMMITTED_SNAPSHOT` are supported; with it on,
the read after the lock still uses a new statement snapshot.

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
trailing spaces, so `[Results]`, `[results]` and `[Results ]` name one table; a resource hashed
from the spelling would give that table three locks and let two callers execute one key. As a
result, receipt tables in one database share one lock space: equal keys in different tables
wait for each other, which costs contention, never a missed lock. Reach the table from the
database that holds it, not through a synonym in another database, whose application locks are
separate.

The wait follows the session's `LOCK_TIMEOUT` and the connection string's command timeout.
When `sp_getapplock` refuses the lock (status -1 to -3 or -999: its timeout, a cancelled request
or a deadlock victim), `AcquireAsync` throws `InvalidOperationException` with that status. A command
timeout surfaces as SqlClient's own exception. A cancelled token gives `OperationCanceledException`,
with SqlClient's exception as the inner one. In every case the caller disposes the transaction.

## Proofs

The [SQL Server
suite](../tests/CommandReceiptsSqlServer.IntegrationTests/CommandReceiptsSqlServer.IntegrationTests.csproj)
runs the shared behaviour, verification and registration suites with `READ_COMMITTED_SNAPSHOT` off,
and the cases of attempts beside each other also with it on. It checks the isolation and identifier
rules and the cached plans that receipts of different lengths share. It also holds an acquisition
that has inserted nothing and checks that a second caller using `[Results]`, `[results]` or
`[Results ]` times out on the same lock, and that the alias replays the holder's receipt after the
commit. It starts one SQL Server 2022 container, which needs about 2 GB of memory, so it is a
Library suite.
