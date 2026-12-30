# Gloaming.CommandReceipts

A command receipt lets a retried command return its first result instead of running again: a store
keeps one row for each action, with the command's input and result, in the transaction that does the
work.

This page is the contract for every database. The page of each package adds what differs there.

## When to use it

- A user, a client or a queue can send one command twice, and running it twice is wrong.
- The command does its work in one PostgreSQL, SQL Server or SQLite transaction that you begin and
  commit.
- A retry repeats an ID that names the action, and the same input.

It is not a cache of HTTP responses, and it promises no exactly-once effect outside the database: a
call to another service is not part of the transaction.

## Install

Install the store of your database. It brings `Gloaming.CommandReceipts` and the
[storage verification](../Gloaming.StorageVerification/README.md) of that database:

```bash
dotnet add package Gloaming.CommandReceipts.Postgres
```

| Package | Store | Serializes attempts with |
| --- | --- | --- |
| [`Gloaming.CommandReceipts.Postgres`](Gloaming.CommandReceipts.Postgres/README.md) | `PostgresCommandReceipts` (Npgsql) | `pg_advisory_xact_lock` on a hash of the table and key |
| [`Gloaming.CommandReceipts.SqlServer`](Gloaming.CommandReceipts.SqlServer/README.md) | `SqlServerCommandReceipts` (Microsoft.Data.SqlClient) | `sp_getapplock`, exclusive, owned by the transaction, on a hash of the key within the database |
| [`Gloaming.CommandReceipts.Sqlite`](Gloaming.CommandReceipts.Sqlite/README.md) | `SqliteCommandReceipts` (Microsoft.Data.Sqlite) | the database write lock, taken by the first statement |

A project that only calls a store can reference `Gloaming.CommandReceipts` alone. It holds
`CommandReceiptStore`, the base class of the three stores, with `CommandReceiptKey`,
`CommandReceiptContent` and `CommandReceiptConflictException`, and brings only
[`Gloaming.AdoNet`](../Gloaming.AdoNet/README.md).

An application with EF Core can add the mapping package of its database, so that
[its migrations create the table](#schema-deployment-and-result-readers). The stores don't use it.

## Example

```csharp
var receipts = new PostgresCommandReceipts("orders", "command_results");
var key = new CommandReceiptKey(admittedScope, "submit-order", logicalActionId);

await using var transaction = await connection.BeginTransactionAsync(token);
var stored = await receipts.AcquireAsync(transaction, key, canonicalInputV1, token);
if (stored is not null)
    return ReadSupportedResult(stored); // never execute again because decoding fails

var result = await MakeBusinessDecision(transaction, token);
if (!result.Accepted)
    return result; // no receipt; dispose the transaction

await receipts.RetainAsync(
    transaction,
    key,
    canonicalInputV1,
    new CommandReceiptContent(1, EncodeResultOrReference(result)),
    token);
await transaction.CommitAsync(token);
return result;
```

Authenticate and admit the operation, and check the caller's current permission, before this code.

## Guides

- [Operation](#operation) and [registration](#registration): the two calls and the service collection.
- [Identity, concurrency and atomicity](#identity-concurrency-and-atomicity): keys, text, size,
  transactions and failures.
- [Retention and authorization](#retention-and-authorization-contract): how long to keep a receipt.
- [Schema, deployment and result readers](#schema-deployment-and-result-readers) and
  [verifying the table](#verifying-the-table).
- [Sales in the Wholesale sample](../../samples/Wholesale/modules/Sales/command-receipts.md) uses
  receipts with tenant ownership and row security.

## Operation

A store is a plain object bound to one table. Construct it, or [register it](#registration). Every
store derives from `CommandReceiptStore`, so module code can take that type and leave the database to
its composition. The base is not an extension point for other databases: its protected steps may
change in any release.

`AcquireAsync` waits for any other attempt that holds the key, then reads the stored receipt. It
returns null when the caller may decide, returns the original result when the stored input is
ordinally equal, and throws `CommandReceiptConflictException`, with the `Key`, when it differs.

`RetainAsync` inserts the completed receipt at once, before any later business save. Commit only
when every write in the transaction succeeded: a caller that catches a failed save and commits
anyway commits the receipt without that work. Retaining a second time for one key fails with the
database's primary-key violation.

The returned result is not proof of a new commit. An equal replay returns the **original** outcome,
which can be older than the current business state; query the current state separately when you need it.

An EF caller begins the transaction through its context and passes
`database.Database.CurrentTransaction!.GetDbTransaction()`; business changes saved with
`SaveChanges` in that transaction commit and roll back with the receipt. A Dapper caller passes
its own transaction.

## Registration

Each database package has one registration method. It takes the constructor's arguments, with the
same defaults, and a store key: a type that names the module, such as its `DbContext`:

```csharp
services.AddPostgresCommandReceipts<OrdersDbContext>("orders", "command_results");

public sealed class SubmitOrder(
    [FromKeyedServices(typeof(OrdersDbContext))] CommandReceiptStore receipts)
```

| Method | Binds | Lifetime |
| --- | --- | --- |
| `AddPostgresCommandReceipts<TStore>(schema, table, maxTextBytes)` | `CommandReceiptStore` under the key `typeof(TStore)` | Singleton |
| `AddSqlServerCommandReceipts<TStore>(schema, table, maxTextBytes)` | The same | Singleton |
| `AddSqliteCommandReceipts<TStore>(schema, table, maxTextBytes)` | The same | Singleton |

The store keeps nothing between calls, so all scopes share one. A name or budget that the
constructor rejects is rejected at registration, and so is a second registration for one store
key, with `InvalidOperationException`, because one of the two tables would never be used.
Registration creates no table and starts nothing. It records the table under `TStore` for the
[one verification](#verifying-the-table); a store that you construct yourself is not recorded.

## Verifying the table

A receipt table with a mistake in it can still accept receipts. Without its primary key, it doesn't
refuse a second receipt for one key. Under a case-insensitive collation, it takes the scopes `Tenant`
and `tenant` for one. Two methods compare the live table with the table that this version's
`CreateTableSql()` creates, and throw one `InvalidOperationException` that lists every difference:

```csharp
// Every table registered under the key: receipts, and for example an outbox and an inbox.
await app.Services.VerifyGloamingStorageAsync<OrdersDbContext>(connection, cancellationToken);

// One table, also of a store that you constructed.
await receipts.VerifyTableAsync(connection, cancellationToken);
```

`VerifyTableAsync` is a method of each database's store, not of `CommandReceiptStore`. Gloaming calls
neither method. The [storage verification](../Gloaming.StorageVerification/README.md) page says where to
call them, [what the connection and the login need](../Gloaming.StorageVerification/README.md#what-it-needs)
and [what is reported, accepted and not seen](../Gloaming.StorageVerification/README.md#what-a-verification-reports).

## Identity, concurrency and atomicity

**The key** is `(ScopeKey, Operation, OperationId)` within the store's table. Scope and operation are
opaque, ordinal strings of at most 256 and 128 UTF-16 code units of well-formed text with no NUL and
no trailing space, so that every database keeps distinct keys distinct: SQL Server compares text
ignoring trailing spaces, and Microsoft.Data.Sqlite stores an unpaired surrogate as U+FFFD. The
operation ID is a nonempty GUID. The tables compare key text ordinally: `COLLATE "C"` on PostgreSQL,
`Latin1_General_100_BIN2` on SQL Server and SQLite's binary default.

**The comparison input** is compared ordinally. The store applies no JSON equivalence, normalization,
hashing or serializer; choose stable comparison text, with a format version in it where the meaning of
the format can change.

**Text.** Comparison input and result follow one rule on every database: well-formed UTF-16 with no
NUL. PostgreSQL text can't hold NUL, Npgsql refuses an unpaired surrogate, and SqlClient and
Microsoft.Data.Sqlite store it as U+FFFD, so the stored text would differ from what the caller
passed: a retry with the same input would conflict, and a different input could replay the result.
`AcquireAsync` and `RetainAsync` therefore refuse such input with an `ArgumentException` before taking
the lock or inserting, and `CommandReceiptContent` refuses such a payload when it is constructed.
Nothing is normalized; U+FFFD, supplementary characters, a byte-order mark and trailing spaces are kept
exactly.

**Size.** Comparison input and result are each at most the store's budget in UTF-8, the `maxTextBytes`
constructor argument: 1 MiB (`CommandReceiptStore.DefaultMaxTextBytes`, 1,048,576 bytes) unless set.
Receipts are kept for the module's lifetime and every replay reads both back, so the budget bounds what
one accepted action can store:

```csharp
var receipts = new PostgresCommandReceipts("orders", "command_results", maxTextBytes: 4 * 1024);
```

`AcquireAsync` refuses larger input before the lock, and `RetainAsync` larger input or a larger
result before the insert, with an `ArgumentException`; roll the transaction back, and the key stays
unclaimed. Pass a digest of a large comparison input and store a reference to a large result. A stored
result is not measured when it is replayed, but the input the caller passes always is: after you lower
the budget, an action stored with longer input can't be replayed.

**Concurrency.** One transaction holds a key until it commits or rolls back. A competing attempt on the
same key waits, then reads in a new statement and sees the holder's commit: PostgreSQL and SQL Server
require a `ReadCommitted` transaction for that (a transaction snapshot could predate the commit), and
SQLite reads after taking the write lock. Lock hash collisions only serialize unrelated actions; the
full key and input decide identity. Attempts with other operation IDs compete as any two transactions
do: the store does not infer equal intent from entity IDs or equal-looking payloads. All writers of a
table must use its store, and the table's name and schema, the keys and the lock protocol must stay the
same across a rolling deployment.

**Transactions.** A store refuses these in `AcquireAsync` and in `RetainAsync`:

- Any transaction while an ambient `System.Transactions` transaction is current, with
  `InvalidOperationException` before any SQL. The transaction you pass isn't part of the ambient one, so
  the receipt would stay committed after the ambient transaction rolled back, and a retry would replay a
  result whose other writes are gone. Call the store outside a `TransactionScope`.
- A transaction that has ended: Npgsql throws when the store uses it, and SqlClient and
  Microsoft.Data.Sqlite clear the transaction's connection, which the store rejects.

**Failures.** Unless you cancelled, a driver exception, such as a primary-key violation, a command
timeout or `SQLITE_BUSY`, propagates unchanged; only a lock that `sp_getapplock` refuses by status
becomes an `InvalidOperationException`. A stored format version below 1 or too large for an `int`, or a stored
result that the driver reads with NUL or an unpaired surrogate, makes `AcquireAsync` throw
`InvalidDataException`; only SQL from elsewhere stores one. A cancelled call throws
`OperationCanceledException` with your token, and with the driver's exception inside if there was
one. That can be an unrelated error that arrived after the cancellation, so read it before you
repeat the attempt. On SQLite a wait for the write lock doesn't see the token: the call throws only
when the lock is released or the command timeout passes, and has then written nothing. A
`RetainAsync` that gets the lock can also complete normally. Cancelling a waiting caller does not
cancel the holder or prove that its work failed.

After an error, a cancellation or an uncertain commit, dispose the transaction, then reconcile from
fresh state with the original operation ID. The end of the connection or process releases the lock and
rolls back; rollback leaves no receipt. An equal attempt in a new transaction recovers a commit whose
response was lost.

**Timeouts.** The stores never set a command timeout: each command takes its connection's default,
which is the connection string's unless something sets it on the connection. On SQLite, EF's
`CommandTimeout` option replaces it on a connection that EF creates or that you pass to `UseSqlite`,
not on one set with `SetDbConnection`.

## Retention and authorization contract

**Keep completed receipts for the module's lifetime.** There is no expiry, prune operation or
cleanup worker, so storage grows with accepted actions. `retained_at` records the database's time when the
receipt was inserted, and a replay leaves it as it is. To keep sensitive data out of the table, store
references whose meaning stays retrievable by authorized callers.

Deleting a receipt, or replacing the table, **ends duplicate protection** for the removed keys: an old
action may execute again if it is still admitted. Stop admitting old action IDs before you remove their
receipts, if executing them again is wrong. Deleting the business entity does not delete its receipt.

Scope is not admission. Authenticate, authorize and admit on every attempt before you expose the stored
result. The stores query the full key with SQL, so EF query filters do not apply; database permissions
and row security do. Grant runtime logins only SELECT and INSERT. Privileged SQL, bulk writes and
logins that bypass row security are yours to control.

## Schema, deployment and result readers

Each store's `CreateTableSql()` returns the table's DDL for its database. Copy the literal SQL
into a migration you own (`migrationBuilder.Sql(...)`, a DbUp script or plain SQL); no operation
migrates or provisions anything. [Verify the table](#verifying-the-table) after your migrations.

An application with EF can instead take the table from its model, so that its migrations create and
alter it. The mapping package of its database does that with one method:
[PostgreSQL](Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md),
[SQL Server](Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer/README.md) or
[SQLite](Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite/README.md), where the context also
needs `UseSqliteStrictTables()`. A context may also map the columns itself, as
[Sales](../../samples/Wholesale/modules/Sales/command-receipts.md) does for tenant ownership and
row security. The DDL text stays the reference; the shape of a mapping of your own is yours to test.
The columns are `scope_key`, `operation`, `operation_id`, `format_version` (positive), `input`,
`result` and `retained_at`, with the full key as primary key. The stores' SQL names all but the last, so a
mapping of your own can't rename those. It leaves `retained_at` to the column's default, the database clock.

`CommandReceiptContent.FormatVersion` identifies **your** result format; the store does not decode it.
Keep old readers and comparison encodings as long as receipts written with them can be replayed, and
deploy readers before new result writers. A version of your application that finds a result it can't
read must fail without making the business decision again; restoring a compatible reader recovers the
same result. A changed operation name, scope or table makes old actions new again, and a changed lock
protocol stops old and new writers from coordinating.

The table and lock protocols are V1 on each database.
[Before 1.0](../../docs/compatibility.md#pre-10-versions) a release may change them without reading the
receipts that an earlier Gloaming version stored; you decide whether to migrate, drain or discard those
receipts.
