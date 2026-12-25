# Gloaming.CommandReceipts.Postgres

Logical-command receipts on PostgreSQL over the caller's Npgsql transaction. The
[family contract](../README.md) states the operation, identity, retention, authorization and
deployment obligations; this page adds what is specific to PostgreSQL. The package references
`Gloaming.CommandReceipts`, `Gloaming.StorageVerification.Postgres` and Npgsql, and no EF.

## Setup

```csharp
var receipts = new PostgresCommandReceipts("orders", "command_results");
string ddl = receipts.CreateTableSql(); // copy into a migration you own
await receipts.VerifyTableAsync(connection, cancellationToken); // after the migration
```

Or [register the store](../README.md#registration) under a store key, and [verify its
table](../README.md#verifying-the-table) together with everything else registered there:

```csharp
services.AddPostgresCommandReceipts<OrdersDbContext>("orders", "command_results");

await app.Services.VerifyGloamingStorageAsync<OrdersDbContext>(connection, cancellationToken);
```

Both verifications need the `TEMPORARY` privilege on the database, which PostgreSQL grants to
every role by default, and no right on the table.

Instead of copying the DDL, an EF application can map the table with the optional
[Gloaming.CommandReceipts.EntityFrameworkCore.Postgres](../Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md),
and EF writes the migrations.

The schema and table names are quoted identifiers. Each must be nonblank, contain no NUL and
have at most 63 UTF-8 bytes, because PostgreSQL truncates a longer identifier and would alias
differently locked names; the constructor rejects any other name with an `ArgumentException` for
that parameter. The DDL creates the table in an existing schema:

```sql
CREATE TABLE "orders"."command_results" (
    scope_key character varying(256) COLLATE "C" NOT NULL,
    operation character varying(128) COLLATE "C" NOT NULL,
    operation_id uuid NOT NULL,
    format_version integer NOT NULL CHECK (format_version > 0),
    input text NOT NULL,
    result text NOT NULL,
    PRIMARY KEY (scope_key, operation, operation_id)
);
```

Pass a transaction that is active and `ReadCommitted`, which is Npgsql's and EF's default:
`AcquireAsync` rejects any other isolation level, because a `RepeatableRead` or `Serializable`
snapshot could predate the previous holder's commit. The input and result follow the family's
[text rule](../README.md#identity-concurrency-and-atomicity), which also keeps out the NUL that
PostgreSQL text cannot hold.

## V1 lock frame

`AcquireAsync` takes `pg_advisory_xact_lock` on a 64-bit key: SHA-256 over the UTF-8 prefix
`Gloaming.CommandReceipts/PostgreSQL/v1` followed by one NUL byte, then five strings in order:
schema, table, scope, operation and the lowercase `D` GUID. Each string has a signed 32-bit
big-endian UTF-8 byte length followed by its bytes. The first eight digest bytes are read as a
signed big-endian Int64. Current V1 vector: `deployment`, `logical_actions`, `admitted-tenant`,
`publish`, `1d700000-0000-0000-0000-000000000001` gives `-2187035804754743166`. Writers that
use different frames do not coordinate: drain old writers before deploying a release that
changes it.

## Proofs

The [PostgreSQL
suite](../tests/CommandReceiptsPostgres.Tests/CommandReceiptsPostgres.Tests.csproj) runs the
shared behaviour, verification and registration suites and checks the V1 vector by holding the
literal lock and observing that an acquisition waits for it. It also checks that cancelling a
waiting attempt faults only that attempt while the holder still commits, the isolation and
identifier rules, and an EF caller that saves business changes on the context's transaction.
