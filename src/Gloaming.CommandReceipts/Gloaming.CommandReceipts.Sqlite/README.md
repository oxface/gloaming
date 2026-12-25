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

The schema is `main` or an attached database. The names are quoted with double quotes; each must
be nonblank and contain no NUL. The DDL creates a `STRICT` table; the operation ID is stored as
lowercase `D` text:

```sql
CREATE TABLE "main"."command_results" (
    scope_key TEXT NOT NULL,
    operation TEXT NOT NULL,
    operation_id TEXT NOT NULL,
    format_version INTEGER NOT NULL CHECK (format_version > 0),
    input TEXT NOT NULL,
    result TEXT NOT NULL,
    PRIMARY KEY (scope_key, operation, operation_id)
) STRICT;
```

## The write lock serializes attempts

SQLite has one writer per database. `AcquireAsync` first runs a write statement that changes no
row, so the transaction holds the write lock before it reads the retained receipt; a competing
attempt waits behind it for the connection's busy timeout (`Default Timeout`, 30 seconds unless
set). The default `BeginTransaction()` begins `IMMEDIATE` and already holds the lock; a
`deferred` transaction takes it at that statement.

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
  DDL doesn't, and the proofs run in WAL mode only.

## Proofs

The [SQLite suite](../tests/CommandReceiptsSqlite.Tests/CommandReceiptsSqlite.Tests.csproj) needs
no container. It runs the shared behaviour suite with deferred and with immediate caller
transactions on a WAL database file, and the verification and registration suites once. SQLite
exposes no lock waits, so the shared waiting case only waits a fixed time; the suite adds a
deterministic one: while a deferred holder has acquired but written nothing, a deferred competitor
fails with `SQLITE_BUSY` after a one-second busy timeout instead of reading past it, and a new
transaction replays the holder's receipt after the commit. It also checks the stale-read failure
and the identifier rule.
