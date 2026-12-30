# Gloaming.CommandReceipts.Sqlite

The SQLite store for command receipts, on the caller's Microsoft.Data.Sqlite transaction: a retried
command returns its first result instead of running again.

## When to use it

Your command does its work in a SQLite transaction, through Microsoft.Data.Sqlite, Dapper or EF Core,
and a retry must not run it twice. [When a receipt fits](../README.md#when-to-use-it) is the same on
every database. SQLite adds [limits](#the-write-lock-serializes-attempts): one writer at a time, on one
host.

## Install

```bash
dotnet add package Gloaming.CommandReceipts.Sqlite
```

It brings `Gloaming.CommandReceipts` and `Gloaming.StorageVerification.Sqlite`, and not EF Core. It
uses the base ADO.NET types and the driver of your connection, so your project references
`Microsoft.Data.Sqlite` itself.

## Example

```csharp
var receipts = new SqliteCommandReceipts("main", "command_results");
string ddl = receipts.CreateTableSql(); // copy into a migration you own

var stored = await receipts.AcquireAsync(transaction, key, input, cancellationToken);
```

Or [register the store](../README.md#registration) under a store key:

```csharp
services.AddSqliteCommandReceipts<OrdersDbContext>("main", "command_results");
```

## Guides

- [Gloaming.CommandReceipts](../README.md): the contract for every database, with a whole command, keys,
  failures, retention and deployment. This page adds what is specific to SQLite.
- [Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite](../Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite/README.md):
  an EF application can map the table instead of copying the DDL, and EF writes the migrations.
- [Storage verification](../../Gloaming.StorageVerification/README.md): what the check of the table
  reports.

## The table

The schema is `main` or an attached database. The names are quoted with double quotes; each must
be nonblank and contain no NUL, and the constructor rejects any other name with an `ArgumentException`
for that parameter. The DDL creates a `STRICT` table; the operation ID is stored as lowercase `D` text:

```sql
CREATE TABLE "main"."command_results" (
    scope_key TEXT NOT NULL,
    operation TEXT NOT NULL,
    operation_id TEXT NOT NULL,
    format_version INTEGER NOT NULL,
    input TEXT NOT NULL,
    result TEXT NOT NULL,
    retained_at INTEGER NOT NULL DEFAULT (CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)),
    PRIMARY KEY (scope_key, operation, operation_id),
    CONSTRAINT ck_command_receipt_format_version CHECK (format_version > 0),
    CONSTRAINT ck_command_receipt_id_format CHECK (operation_id GLOB replace('hhhhhhhh-hhhh-hhhh-hhhh-hhhhhhhhhhhh', 'h', '[0-9a-f]'))
) STRICT;
```

The store finds a receipt by the text of its operation ID. It would not find a row in another form,
so the command would run again. The `ck_command_receipt_id_format` check therefore refuses a row in
any other form that has no NUL.

If you read or write the table yourself, bind the operation ID as the text of `id.ToString()`.
Microsoft.Data.Sqlite sends a `Guid` parameter in upper case, so a read finds nothing and an insert
is refused. `INSERT OR IGNORE` skips a refused row without an error.

[Verify the table](../README.md#verifying-the-table) after your migrations, also on a file opened
read-only. It reports a table that lacks the check. Add the check once every row satisfies it; SQLite
adds one to an existing table from version 3.53:

```sql
UPDATE "main"."command_results" SET operation_id = lower(operation_id);
ALTER TABLE "main"."command_results" ADD CONSTRAINT ck_command_receipt_id_format
    CHECK (operation_id GLOB replace('hhhhhhhh-hhhh-hhhh-hhhh-hhhhhhhhhhhh', 'h', '[0-9a-f]'));
```

If the update fails with a primary-key violation, one operation has a receipt in each letter case.
The command may have run twice, so decide which receipt to keep. If the `ALTER TABLE` fails, a row
holds another form, such as an ID in braces.

## The write lock serializes attempts

SQLite has one writer per database. `AcquireAsync` first runs a write statement that changes no
row, so the transaction holds the write lock before it reads the stored receipt; a competing
attempt waits behind it for the command timeout, the connection string's `Default Timeout` of 30
seconds unless [something sets another](../README.md#identity-concurrency-and-atomicity). The default
`BeginTransaction()` begins `IMMEDIATE` and already holds the lock; a `deferred` transaction takes it at
that statement. Cancellation does not interrupt the wait: the call throws `OperationCanceledException`
only when the lock is released or the timeout passes, in the second case with the driver's
`SQLITE_BUSY` inside. It has written nothing.

Limits that follow from the single writer:

- **Every attempt blocks every other writer** for as long as its transaction runs, business
  writes included. Another writer waits for its own command timeout and then fails with
  `SQLITE_BUSY`.
- **A deferred transaction that has already read can't take the lock** once another connection
  has committed since that read: in WAL mode SQLite refuses the upgrade with
  `SQLITE_BUSY_SNAPSHOT`, which Microsoft.Data.Sqlite retries until the command timeout. The
  attempt then fails closed, executes nothing and stores nothing; retry in a new transaction.
  Acquire before reading, or begin the transaction `IMMEDIATE`.
- **One host.** File locking needs a local file system. The consumer sets the journal mode; the
  DDL doesn't, and the store is tested in WAL mode only.
