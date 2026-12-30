# Gloaming.CommandReceipts.Postgres

The PostgreSQL store for command receipts, on the caller's Npgsql transaction: a retried command
returns its first result instead of running again.

## When to use it

Your command does its work in a PostgreSQL transaction, through Npgsql, Dapper or EF Core, and a retry
must not run it twice. [When a receipt fits](../README.md#when-to-use-it) is the same on every database.

## Install

```bash
dotnet add package Gloaming.CommandReceipts.Postgres
```

It brings `Gloaming.CommandReceipts`, `Gloaming.AdoNet.Postgres`, `Gloaming.StorageVerification.Postgres` and
Npgsql, and not EF Core.

## Example

```csharp
var receipts = new PostgresCommandReceipts("orders", "command_results");
string ddl = receipts.CreateTableSql(); // copy into a migration you own

var stored = await receipts.AcquireAsync(transaction, key, input, cancellationToken);
```

Or [register the store](../README.md#registration) under a store key:

```csharp
services.AddPostgresCommandReceipts<OrdersDbContext>("orders", "command_results");
```

## Guides

- [Gloaming.CommandReceipts](../README.md): the contract for every database, with a whole command, keys,
  failures, retention and deployment. This page adds what is specific to PostgreSQL.
- [Gloaming.CommandReceipts.EntityFrameworkCore.Postgres](../Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md):
  an EF application can map the table instead of copying the DDL, and EF writes the migrations.
- [Storage verification](../../Gloaming.StorageVerification/README.md): what the check of the table
  reports.

## The table

The schema and table names are quoted identifiers. Each must be nonblank, contain no NUL and
have at most 63 UTF-8 bytes, because PostgreSQL truncates a longer identifier and would alias
differently locked names; the constructor rejects any other name with an `ArgumentException` for
that parameter. The DDL creates the table in an existing schema:

```sql
CREATE TABLE "orders"."command_results" (
    scope_key character varying(256) COLLATE "C" NOT NULL,
    operation character varying(128) COLLATE "C" NOT NULL,
    operation_id uuid NOT NULL,
    format_version integer NOT NULL,
    input text NOT NULL,
    result text NOT NULL,
    retained_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (scope_key, operation, operation_id),
    CONSTRAINT ck_command_receipt_format_version CHECK (format_version > 0)
);
```

[Verify the table](../README.md#verifying-the-table) after your migrations. The login needs the
`TEMPORARY` privilege on the database, which PostgreSQL grants to every role by default, and a
connection that can write. It needs no right on the table.

## The transaction

Pass a transaction that is active and `ReadCommitted`, which is Npgsql's and EF's default:
`AcquireAsync` rejects any other isolation level with `InvalidOperationException`, because a
`RepeatableRead` or `Serializable` snapshot could predate the previous holder's commit. A cancelled or
failed statement aborts the transaction in PostgreSQL, so roll it back.

A failed statement surfaces as Npgsql's own exception. When your own token is cancelled, you get
`OperationCanceledException` instead, with Npgsql's exception, if there was one, as the inner one. The
store can't tell whether your cancellation caused that failure, so read the inner exception.

## V1 lock frame

`AcquireAsync` takes `pg_advisory_xact_lock` on a 64-bit key: SHA-256 over the UTF-8 prefix
`Gloaming.CommandReceipts/PostgreSQL/v1` followed by one NUL byte, then five strings in order:
schema, table, scope, operation and the lowercase `D` GUID. Each string has a signed 32-bit
big-endian UTF-8 byte length followed by its bytes. The first eight digest bytes are read as a
signed big-endian Int64. The V1 vector: `deployment`, `logical_actions`, `admitted-tenant`,
`publish`, `1d700000-0000-0000-0000-000000000001` gives `-2187035804754743166`. Writers that
use different frames do not coordinate: drain old writers before deploying a release that
changes it.
