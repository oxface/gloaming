# Gloaming.CommandReceipts

Explicit logical-command receipts on PostgreSQL, SQL Server and SQLite. Equal retained attempts
return the original business result; different comparison input under the same logical identity
conflicts. Each store serializes attempts on one key, compares retained input and inserts the
completed receipt, all on the caller's ADO.NET transaction. The consumer owns admission,
identity, codecs, schema, migrations and commit. The packages have no EF, Messaging, actor,
tenancy, HTTP or Hosting dependency.

| Package | Store | Serializes attempts with |
| --- | --- | --- |
| `Gloaming.CommandReceipts` | `CommandReceiptStore`, the abstract base every store derives, which holds the acquire and retain sequence; `CommandReceiptKey`, `CommandReceiptContent` and `CommandReceiptConflictException` | |
| [`Gloaming.CommandReceipts.Postgres`](Gloaming.CommandReceipts.Postgres/README.md) | `PostgresCommandReceipts` (Npgsql) | `pg_advisory_xact_lock` on a hash of the table and key |
| [`Gloaming.CommandReceipts.SqlServer`](Gloaming.CommandReceipts.SqlServer/README.md) | `SqlServerCommandReceipts` (Microsoft.Data.SqlClient) | `sp_getapplock`, exclusive, owned by the transaction, on a hash of the key within the database |
| [`Gloaming.CommandReceipts.Sqlite`](Gloaming.CommandReceipts.Sqlite/README.md) | `SqliteCommandReceipts` (Microsoft.Data.Sqlite) | the database write lock, taken by the first statement |

Every lock releases when the caller's transaction commits or rolls back.

## Operation

A store is a plain object bound to one table; nothing is registered. Every store derives
`CommandReceiptStore`, so module code can take that type and leave the database to its
composition. The base is not an extension point for other databases: its protected steps may
change in any release. After authenticating and admitting the operation and checking current
resource permission:

```csharp
var receipts = new PostgresCommandReceipts("orders", "command_results");
var key = new CommandReceiptKey(admittedScope, "submit-order", logicalActionId);

await using var transaction = await connection.BeginTransactionAsync(token);
var retained = await receipts.AcquireAsync(transaction, key, canonicalInputV1, token);
if (retained is not null)
    return ReadSupportedResult(retained); // never execute again because decoding fails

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

An EF caller begins the transaction through its context and passes
`database.Database.CurrentTransaction!.GetDbTransaction()`; business changes saved with
`SaveChanges` in that transaction commit and roll back with the receipt. A Dapper caller passes
its own transaction.

`AcquireAsync` waits for any other attempt holding the key, then reads the retained receipt. It
returns null when the caller may decide, returns the original result when the retained input is
ordinally equal, and throws `CommandReceiptConflictException`, with the `Key`, when it differs.
`RetainAsync` inserts the completed receipt at once, before any later business save. Commit only
when every write in the transaction succeeded: a caller that catches a failed save and commits
anyway commits the receipt without that work. Retaining a second time for one key fails with the
database's primary-key violation.

The returned result is not proof of a new commit. An equal replay returns the **original**
outcome, possibly older than current business state; query current state separately when
needed.

## Identity, concurrency and atomicity

The full key is `(ScopeKey, Operation, OperationId)` within the selected table. Scope and
operation are opaque, ordinal strings of at most 256 and 128 UTF-16 code units of well-formed
text with no NUL and no trailing space, so that every database keeps distinct keys distinct: SQL
Server compares text ignoring trailing spaces, and Microsoft.Data.Sqlite stores an unpaired
surrogate as U+FFFD. The operation ID is a nonempty GUID. Each published table compares key
text ordinally: `COLLATE "C"` on PostgreSQL, `Latin1_General_100_BIN2` on SQL Server and
SQLite's binary default. Inputs are compared ordinally. No JSON equivalence, normalization,
hashing of business payloads or serializer is chosen; choose stable comparison text, including
explicit format meaning where necessary.

Comparison input and result payloads follow one text rule on every database: well-formed UTF-16
with no NUL. PostgreSQL text can't hold NUL, Npgsql refuses an unpaired surrogate, and SqlClient
and Microsoft.Data.Sqlite store it as U+FFFD, so the retained text would differ from what the
caller passed: a retry with the same input would conflict, and a different input could replay
the result. `AcquireAsync` and `RetainAsync` therefore refuse such input with an
`ArgumentException` before taking the lock or inserting, and `CommandReceiptContent` refuses
such a payload when it is constructed. Nothing is normalized; U+FFFD, supplementary characters,
a byte-order mark and trailing spaces are kept exactly.

Comparison input and the result payload are each at most the store's budget in UTF-8, the
`maxTextBytes` constructor argument: 1 MiB (`CommandReceiptStore.DefaultMaxTextBytes`, 1,048,576
bytes) unless set. Receipts are kept for the module's lifetime and every replay reads both back,
so the budget bounds what one accepted action can retain:

```csharp
var receipts = new PostgresCommandReceipts("orders", "command_results", maxTextBytes: 4 * 1024);
```

`AcquireAsync` refuses larger input before the lock, and `RetainAsync` larger input or a larger
result before the insert, with an `ArgumentException`; roll the transaction back, and the key stays
unclaimed. Pass a digest of a large comparison input and retain a reference to a large result. A
stored result is not measured when it is replayed, but the input the caller passes always is: after
the budget is lowered, an action retained with longer input can no longer be replayed.

One transaction holds a key until it ends. A competing same-key attempt waits, then reads in a
new statement and sees the holder's commit: PostgreSQL and SQL Server require a
`ReadCommitted` transaction for that (a transaction snapshot could predate the commit), and
SQLite reads after taking the write lock. Lock hash collisions only serialize unrelated
actions; the full key and input decide identity. All writers of a table must use its store, and
placement, keys and the lock protocol must stay stable across a rolling deployment. Other
operation IDs compete through ordinary business concurrency. The library does not infer equal
intent from entity IDs or equal-looking payloads.

A store refuses an ambient `System.Transactions` transaction with `InvalidOperationException` before
any SQL, in `AcquireAsync` and in `RetainAsync`: the transaction you pass isn't part of the ambient
one, so the receipt would stay committed after the ambient transaction rolled back, and a retry
would replay a result whose other writes are gone. Call the store outside a `TransactionScope`.

A store refuses a transaction that has ended: Npgsql throws when the store uses it, and SqlClient
and Microsoft.Data.Sqlite clear the transaction's connection, which the store rejects. The
stores classify no database error. A driver exception, such as a primary-key violation, a
command timeout or `SQLITE_BUSY`, propagates unchanged; only a lock that `sp_getapplock` refuses
by status becomes an `InvalidOperationException`. The stores make no retry or outcome decision
that an error classifier would serve. On error,
cancellation or an uncertain commit, dispose the transaction, then reconcile from fresh state
with the original logical ID. Cancelling a waiting caller does not cancel the holder or prove
that its work failed. Connection or process death releases the lock and rolls back; rollback
leaves no receipt. A lost commit response is recovered by an equal attempt in a new transaction.
External provider calls are outside the database transaction; no exactly-once external effect is
promised. The stores never set a command timeout: each command takes its connection's default,
which is the connection string's unless something sets it on the connection. On SQLite, EF's
`CommandTimeout` option replaces it on a connection that EF creates or that you pass to
`UseSqlite`, not on one set with `SetDbConnection`.

## Retention and authorization contract

**Retain completed receipts for the consuming module's lifetime** as the initial supported
policy. There is no clock, TTL, automatic expiry, prune operation or cleanup worker. Storage
grows with accepted actions. References can minimize retained sensitive data, provided their
meaning remains retrievable by compatible authorized callers.

Receipts are append-only. Explicit owner removal or table retirement **ends duplicate
protection** for removed keys: old actions may execute again if still admitted, and deleting the
business entity alone does not erase its receipt. Retire admission to old action identities
before removing evidence if re-execution is forbidden. A future expiry feature would require a
separately reviewed contract and race proofs.

Scope is not admission. Authenticate, authorize and admit on every attempt before exposing the
retained result. The stores query the full key with SQL, so EF query filters do not apply;
database permissions and row security do. Grant runtime logins SELECT and INSERT only; privileged
SQL, bulk writes and policy bypasses remain consumer responsibilities.

## Schema, deployment and result readers

Each store's `CreateTableSql()` returns the table's DDL for its database. Copy the literal SQL
into a migration you own (`migrationBuilder.Sql(...)`, a DbUp script or plain SQL); no operation
migrates or provisions anything. An EF consumer may instead map the same columns in its own model
so that its migrations create the table, as
[Sales](../../samples/Wholesale/modules/Sales/command-receipts.md) does for row security. The
columns are `scope_key`, `operation`, `operation_id`, `format_version` (positive), `input` and
`result`, with the full key as primary key. The stores' SQL names these columns, so a mapping
can't rename them.

`CommandReceiptContent.FormatVersion` identifies the **consumer's** opaque result format; the
library does not decode it. Keep old readers and comparison encodings until their retained
actions are retired, and deploy readers before new result writers. An older consumer that finds
an unsupported result must fail without making the business decision again; restoring a
compatible reader recovers the same result. A changed operation name, scope or table reopens
identities, and a changed lock protocol stops old and new writers from coordinating. The storage
and lock protocols are V1 on each database. Before 1.0 a release may change them without reading
receipts stored by an earlier Gloaming version; you decide whether to migrate, drain or discard those
receipts. The result is a business DTO or reference, not an HTTP response replay cache.

## Executable proofs

One [behaviour suite](tests/TestSupport/ReceiptBehaviour.cs) drives each store through the
`CommandReceiptStore` base on every database: eight concurrent attempts on one key execute once
and all return its result, equal attempts replay the retained result exactly and changed input
conflicts, input outside the text rule or over the size budget is refused before anything
executes and such results before anything is stored, input and result at the budget, default or
configured, are kept exactly, a result longer than the reading store's budget is replayed,
rollback leaves the key unclaimed, owner removal reopens a key, key text is ordinal, a key of the
longest scope and operation in three-byte characters is kept, a waiting
attempt replays what its holder commits, and an ended transaction and one beside an ambient
transaction are refused. It runs on
[PostgreSQL](tests/CommandReceiptsPostgres.Tests/CommandReceiptsPostgres.Tests.csproj), on
[SQLite](tests/CommandReceiptsSqlite.Tests/CommandReceiptsSqlite.Tests.csproj) with deferred and
immediate caller transactions, and on
[SQL Server](tests/CommandReceiptsSqlServer.IntegrationTests/CommandReceiptsSqlServer.IntegrationTests.csproj)
with `READ_COMMITTED_SNAPSHOT` off and on. Each suite adds what only its store does: the
PostgreSQL V1 lock vector, a cancelled waiter beside a holder that still commits, isolation and
identifier rules and an EF caller; the SQL Server
isolation and identifier rules and one lock for every spelling of a table; SQLite's identifier
rule, a deterministic deferred contention case and its failure after a stale deferred read.
[Sales](../../samples/Wholesale/modules/Sales/command-receipts.md) adds permission checks, row
security, required reactions, workflow outbox composition and real process death. The key and
result rules every store shares need [no database](tests/CommandReceipts.Tests/CommandReceipts.Tests.csproj). These proofs
do not certify custom table shapes or production capacity.
