# Storage-seam prototype (throwaway)

Evidence for the storage-seam ADR (0050). This directory is never merged. It answers one
question: can each database's Messaging storage be a standalone ADO.NET utility, called with the
caller's own `DbConnection` and `DbTransaction`, with one provider-neutral EF adapter that names no
database package, and no provider interface that Gloaming calls?

| Project | Stands in for | References |
| --- | --- | --- |
| `Seam.Contracts` | contracts moving into `Gloaming.Messaging` | `Gloaming.Messaging` only |
| `Seam.Postgres` | `Gloaming.Messaging.Postgres` | Npgsql, no EF |
| `Seam.SqlServer` | `Gloaming.Messaging.SqlServer` | Microsoft.Data.SqlClient, no EF |
| `Seam.Sqlite` | `Gloaming.Messaging.Sqlite` | Microsoft.Data.Sqlite, no EF |
| `Seam.EntityFrameworkCore` | the thin EF adapter | EF Core Relational, no driver, no database package |
| `Seam.Behaviour` | the one behaviour suite (test-only) | xUnit v3 extensibility, Dapper |
| `Seam.<Db>.Tests` | one suite per database: derives the suite once, supplies a harness | the database package and its EF provider |

Scope: outbox (enqueue, claim, complete, failure accounting, lease fence), inbox (intake, one
processing step with savepoint and failure accounting), command receipts. Not prototyped: route
selection, dead-letter readers, retention, diagnostics, telemetry, cancellation rules beyond
"completion and accounting ignore the token".

## Run

```sh
export DOCKER_HOST=unix:///run/user/$(id -u)/podman/podman.sock
export SEAM_REPORT=/tmp/seam-report.txt   # each test appends one measured line
dotnet test prototypes/storage-seam/Seam.Postgres.Tests
dotnet test prototypes/storage-seam/Seam.Sqlite.Tests
dotnet test prototypes/storage-seam/Seam.SqlServer.Tests
```

## Results (commit 8458a314, 2026-12-14, SDK 10.0.405)

Each suite: 15 of 15 passed. Containers started per suite: PostgreSQL 1 (`postgres:18.6`, peak
sampled 56 MB), SQLite 0, SQL Server 1 (`mssql/server:2022-latest`, 1.69 GB image, peak sampled
858 MB). Durations: 11.2 s, 11.5 s, 27.8 s. SQLite library version 3.54.0.

| Behaviour | PostgreSQL | SQL Server | SQLite |
| --- | --- | --- | --- |
| Dapper producer, commit then rollback | 1 order + 1 message kept | same | same |
| EF producer, enqueue on `GetDbTransaction()` before or after `SaveChanges` | atomic | atomic | atomic |
| Enqueue on a committed transaction | Npgsql: "Transaction is already completed" | `Connection` is null | `Connection` is null |
| Duplicate message id | `SqlState=23505` | `Number=2627`, `SqlState` null | code 19/1555, `SqlState` null |
| 4 workers, 200 messages | each once, 117 ms, [49, 50, 50, 51] | each once, 1129 ms, [50, 50, 49, 51] | each once, 1803 ms, [200, 0, 0, 0] |
| Publisher fails 3 times, policy dead-letters | 3 × FailureRecorded, row dead-lettered | same | same |
| Lease expires during publish | reclaim Published, late completion ClaimLost | same | same |
| Dispatcher on an EF context's connection | Published | Published | Published |
| Inbox, Dapper handler fails after a write | FailureRecorded, write rolled back, count 1 | same | same |
| Inbox, EF handler, transaction begun through EF | Processed, no `UseTransaction` | same | same |
| Receipts, 8 concurrent attempts | 1 execution, 71 ms | 1 execution, 118 ms | 1 execution, 1361 ms |
| `CreateCommand().CommandTimeout`, connection string 7 s | 7 | 7 | 7 |
| Producer write during a 1500 ms inbox handler | waited 0 ms | 15 ms | 1655 ms |
| Same, 1 s timeout, 2500 ms handler | committed in 12 ms | 18 ms | `SQLITE_BUSY` after 1051 ms |
| Open base `BeginTransactionAsync()`, no statement; another writer | committed in 1 ms | 10 ms | `SQLITE_BUSY` after 1052 ms (IMMEDIATE) |
| EF LINQ `OrderBy(DateTimeOffset)` | translated | translated | `NotSupportedException` |

Earlier SQL Server run (index on `available_at, lease_until, message_id`, which does not match the
claim's `ORDER BY`): each message published once, but the distribution was [0, 0, 198, 2] in
2503 ms. With a sort in the plan, `UPDLOCK` locks every row it reads and `READPAST` makes other
workers see no work. An index in `ORDER BY` order fixed it.

First SQLite run: Microsoft.Data.Sqlite binds `Guid` as TEXT, so `BLOB` id columns in `STRICT`
tables failed ("cannot store TEXT value in BLOB column"). The columns are TEXT now.

Build warning: Microsoft.Data.SqlClient 6.1.3 pulls System.Security.Cryptography.Pkcs 9.0.4
(NU1902, NU1903).

## Mutations

Each mutation was applied, the suite rebuilt and the named proof run, then reverted.

| Mutation | Proof | Outcome |
| --- | --- | --- |
| SQLite receipts without the first-statement write lock | ReceiptsSerializeConcurrentAttempts | failed: SQLite Error 5 'database is locked' |
| SQLite inbox step without the write lock | HandlerTransactionAndOtherWriters | failed: SQLite Error 5 'database is locked' |
| SQLite completion without the lease fence | ExpiredLeaseIsReclaimedAndTheLateCompletionIsFenced | failed: Assert.Equal |
| PostgreSQL receipts without `pg_advisory_xact_lock` | ReceiptsSerializeConcurrentAttempts | failed: 23505 on `receipts_pkey` |
| SQL Server receipts without `sp_getapplock` | ReceiptsSerializeConcurrentAttempts | failed: PRIMARY KEY violation |
