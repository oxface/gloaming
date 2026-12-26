# Gloaming.CommandReceipts.Sqlite

Logical-command receipts on SQLite over the caller's Microsoft.Data.Sqlite transaction. The
[family contract](../README.md) states the operation, identity, retention, authorization and
deployment obligations; this page adds what is specific to SQLite. The package references only
`Gloaming.CommandReceipts` and `Gloaming.StorageVerification.Sqlite`: it uses the base ADO.NET
types, and the caller's connection supplies the driver, so your project references
`Microsoft.Data.Sqlite` itself. It references no EF.

## Setup

```csharp
var receipts = new SqliteCommandReceipts("main", "command_results");
string ddl = receipts.CreateTableSql(); // copy into a migration you own
await receipts.VerifyTableAsync(connection, cancellationToken); // after the migration
```

Or [register the store](../README.md#registration) under a store key, and [verify its
table](../README.md#verifying-the-table) together with everything else registered there:

```csharp
services.AddSqliteCommandReceipts<OrdersDbContext>("main", "command_results");

await app.Services.VerifyGloamingStorageAsync<OrdersDbContext>(connection, cancellationToken);
```

Both verifications also work on a file opened read-only.

Instead of copying the DDL, an EF application can map the table with the optional
[Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite](../Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite/README.md),
and EF writes the migrations.

The schema is `main` or an attached database. The names are quoted with double quotes; each must
be nonblank and contain no NUL. The DDL creates a `STRICT` table; the operation ID is stored as
lowercase `D` text:

```sql
CREATE TABLE "main"."command_results" (
    scope_key TEXT NOT NULL,
    operation TEXT NOT NULL,
    operation_id TEXT NOT NULL,
    format_version INTEGER NOT NULL,
    input TEXT NOT NULL,
    result TEXT NOT NULL,
    PRIMARY KEY (scope_key, operation, operation_id),
    CONSTRAINT ck_command_receipt_format_version CHECK (format_version > 0),
    CONSTRAINT ck_command_receipt_id_format CHECK (operation_id GLOB replace('hhhhhhhh-hhhh-hhhh-hhhh-hhhhhhhhhhhh', 'h', '[0-9a-f]'))
) STRICT;
```

The store finds a receipt by the text of its operation ID. It would not find a row in another form,
so the command would run again. The `ck_command_receipt_id_format` check therefore refuses such a
row.

If you read or write the table yourself, bind the operation ID as the text of `id.ToString()`.
Microsoft.Data.Sqlite sends a `Guid` parameter in upper case, so a read finds nothing and an insert
is refused. `INSERT OR IGNORE` skips a refused row without an error.

[Verifying the table](../README.md#verifying-the-table) reports one that lacks the check. Add it
once every row satisfies it:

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
row, so the transaction holds the write lock before it reads the retained receipt; a competing
attempt waits behind it for the connection's busy timeout (`Default Timeout`, 30 seconds unless
set). The default `BeginTransaction()` begins `IMMEDIATE` and already holds the lock; a
`deferred` transaction takes it at that statement. Cancellation does not interrupt the wait: a call
whose token is cancelled while it waits ends with the driver's exception when the busy timeout
passes.

Limits that follow from the single writer:

- **Every attempt blocks every other writer** for as long as its transaction runs, business
  writes included. The wait is bounded by the busy timeout, after which the writer fails with
  `SQLITE_BUSY`.
- **A deferred transaction that has already read can't take the lock** once another connection
  has committed since that read: in WAL mode SQLite refuses the upgrade with
  `SQLITE_BUSY_SNAPSHOT`, which Microsoft.Data.Sqlite retries until the busy timeout. The
  attempt then fails closed, executes nothing and retains nothing; retry in a new transaction.
  Acquire before reading, or begin the transaction `IMMEDIATE`.
- **One host.** File locking needs a local file system. The consumer sets the journal mode; the
  DDL doesn't, and the shared receipt behaviour runs in WAL mode only.

## Proofs

The [SQLite suite](../tests/CommandReceiptsSqlite.Tests/CommandReceiptsSqlite.Tests.csproj) needs
no container. It runs the shared behaviour, verification and registration suites with deferred
caller transactions on a WAL database file, and the cases of attempts beside each other also with
immediate ones. SQLite exposes no lock waits, so the shared waiting case only waits a fixed time;
the suite adds a deterministic one: while a deferred holder has acquired but written nothing, a
deferred competitor fails with `SQLITE_BUSY` after a one-second busy timeout instead of reading past
it, and a new transaction replays the holder's receipt after the commit. It also checks the
stale-read failure, the identifier rule and that the table refuses an operation ID in another form.
