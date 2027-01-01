# Gloaming.StorageVerification

One call that compares the live tables of the Messaging and CommandReceipts stores that you register, and
tenant row security on PostgreSQL, with what this version of Gloaming needs.

## When to use it

- Your application registers stores of [Messaging](../Gloaming.Messaging/README.md) or
  [CommandReceipts](../Gloaming.CommandReceipts/README.md), or
  [tenant row security](../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md) on
  PostgreSQL.
- You want a missed migration, a dropped check or a login without a right to fail in a test, a deployment
  or at startup, and not in the first message.

It doesn't look at [tables in your own EF model](#what-it-doesnt-cover), such as events and audit entries.

## Install

The storage packages bring it, with the comparison for their database. For a project that only makes the
call:

```bash
dotnet add package Gloaming.StorageVerification
```

| Package | Contents |
| --- | --- |
| `Gloaming.StorageVerification` | `VerifyGloamingStorageAsync`, for applications. For storage packages: `IStorageVerification`, `StorageVerifications` and `TableVerification` |
| `Gloaming.StorageVerification.Postgres` | `PostgresTableVerification`, which reads PostgreSQL's catalog |
| `Gloaming.StorageVerification.SqlServer` | `SqlServerTableVerification`, which reads SQL Server's catalog |
| `Gloaming.StorageVerification.Sqlite` | `SqliteTableVerification`, which reads SQLite's catalog and the statements it stores |

The PostgreSQL package of tenant row security brings only `Gloaming.StorageVerification`. The four
packages bring [`Gloaming.AdoNet`](../Gloaming.AdoNet/README.md), and no other Gloaming family, no EF and no
database driver: your connection supplies the driver.

## Example

```csharp
using Gloaming.StorageVerification;

services.AddPostgresOutbox<SalesDbContext>(new("sales", "outbox"));
services.AddPostgresInbox<SalesDbContext>(new("sales", "inbox"));
services.AddPostgresCommandReceipts<SalesDbContext>("sales");
services.AddPostgresTenantRls<SalesDbContext>();

// The data source of the login that the Sales module runs with.
await using var connection = await salesDataSource.OpenConnectionAsync(cancellationToken);
var verified = await app.Services.VerifyGloamingStorageAsync<SalesDbContext>(connection, cancellationToken);
// command-receipt table sales.command_receipts, inbox table sales.inbox, outbox table sales.outbox,
// tenant row security of Sales.SalesDbContext
```

## Guides

- [Verify everything that is registered](#verify-everything-that-is-registered): which connection to
  pass, when to call it, how it ends, and what it doesn't cover.
- [What it needs](#what-it-needs): the state of the connection and the rights of the login.
- [What a verification reports](#what-a-verification-reports): what is reported, accepted and not seen on
  each database.
- [Gloaming's tables in your EF migrations](../Gloaming.EntityFrameworkCore/docs/mapped-tables.md): why
  EF doesn't see a change made by hand.

## Verify everything that is registered

Each registration method of a storage package that takes a table records that table under its store
key, `AddPostgresTenantRls<TContext>` records the row security of that context under `TContext`, and
`AddPostgresTenantRlsLane<TStore>` records the login of a [tenantless lane](#tenantless-lanes) under
`TStore`. `VerifyGloamingStorageAsync` compares all of them. For one table, call the storage package's
own `Verify…TableAsync` method.

Pass a connection of the module's **runtime login**, not of the login that migrates or owns the
tables. [Tenant row security](#tenant-row-security) verifies the login itself: the call fails on one
that owns the tables or bypasses the policies, and a pass says nothing about any other login.

Without the type argument, the call verifies the storage of every store key. Use that form when all
modules share one database and one login and no lane is registered. Otherwise make one call for each module, on its own
connection, as the [Wholesale worker](../../samples/Wholesale/Worker/WorkerStorage.cs) does.

Nothing makes this call for you. Make it in a test that runs your migrations, in a deployment step
after them, or at startup, before the workers start. A host verifies what that host registers, so an
API and a worker each make their own call. Several replicas can verify at the same time.

- **Something differs:** the call goes on with the rest, and then throws one
  `InvalidOperationException` with a line for each difference. The lines are in the order of the names,
  so those of one table, or of one context's row security, stand together.
- **Nothing is registered** under the key: `InvalidOperationException`, because the key is probably
  wrong.
- **A verification can't run**, because of a missing right or a lost connection: the call ends at once
  with that failure.
- **Nothing differs:** it returns the name of everything it verified once, in ordinal order. Assert
  that list in a test, so that you notice a table that was never registered. Two different tables
  with an equal name, such as `c` in schema `a.b` and `b.c` in schema `a`, give one entry in the
  list, and an equal difference in both gives one line.

Several registrations can name one table, such as those of the outbox, its dispatcher and its dead
letters. The call then compares the table once for each and reports it once.

### Tenant row security

For a context with `AddPostgresTenantRls<TContext>`, the call makes the checks of
[`TenantRls.VerifyAsync`](../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)
on your connection: the policies of every table that the model selects, that row security is enabled
and forced, and the login, with the rights that row security doesn't limit. Each violation is a line
that names its table or role. So the call fails on the login of the migrations, on a superuser, on a
login with `BYPASSRLS` and on a session switched to another role.

One call stays your own: `VerifyAsync` returns the restrictive policies and the exempt roles of each
table for your review. The one call accepts restrictive policies without naming them.

The call creates the context to read its model, in a scope of its own where no tenant is current.
[A context that can't be created
there](../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#in-the-one-storage-verification)
ends the call with an exception that names it.

### Tenantless lanes

A [lane](../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#tenantless-lanes) works
with another login than the tenant contexts, so it has a store key and a call of its own. Register it with the
exempt role that its login uses, and pass a connection of that login:

```csharp
services.AddPostgresTenantRls<AccountsDatabase>();
services.AddPostgresTenantRlsLane<AccountsLane>("accounts_lane");

await using var runtime = await runtimeDataSource.OpenConnectionAsync(cancellationToken);
await app.Services.VerifyGloamingStorageAsync<AccountsDatabase>(runtime, cancellationToken);

await using var lane = await laneDataSource.OpenConnectionAsync(cancellationToken);
await app.Services.VerifyGloamingStorageAsync<AccountsLane>(lane, cancellationToken);
// tenant row security lane of Accounts.AccountsLane
```

The second call makes the checks of
[`TenantRls.VerifyLaneAsync`](../Gloaming.Tenancy/docs/row-security-second-context.md#verify-both-logins),
and compares the tables that you registered under the lane's key, such as the outbox that it dispatches. Each
violation is a line that names the login or the role.

- **A lane is checked only when it is registered.** Nothing else shows that an application has one.
- **Don't register it under the tenant context's key, or verify both without a type argument.** One connection
  would then have to pass as the runtime's and as the lane's login, and none does.
- **One store key takes one lane,** and a second registration throws `InvalidOperationException`. When the
  login of a lane needs the privileges of two exempt roles, register the second one under another key and verify
  that key on a connection of the same login.

### What it doesn't cover

- **A store that you construct yourself.** Nothing records it, and its table is absent from the
  returned names. Verify the table with the storage package's own method, on the same connection:

  ```csharp
  await PostgresMessagingSchema.VerifyOutboxTableAsync(connection, outboxTable, cancellationToken);
  ```

- **Tables in your own EF model**, such as audit entries, events and agent history. You may rename
  them, so only your model says what is right. EF Core has two checks for it:
  `Database.HasPendingModelChanges()` in a test finds a model change without a migration, and
  `Database.GetPendingMigrationsAsync()` at deployment finds a migration that was not applied. Neither
  looks at the live tables, so neither sees a change made by hand, such as a dropped index.
- **Other storage.** Messaging, CommandReceipts and tenant row security record theirs. Nothing
  records the storage of another family.

### The container

The registrations are keyed services of the platform's dependency injection. A container that replaces
the platform's must support keyed services, and for the form without a type argument also
`GetKeyedServices` with `KeyedService.AnyKey`, which returns the services of every key. The call is
tested with the platform's container only. A container that doesn't know `AnyKey` and returns nothing
for it fails the call as if nothing were registered.

## What it needs

This holds for the one call and for a storage package's own method. The connection is open and has no
transaction, whether begun through the driver or with SQL text, also by SQL Server's
`SET IMPLICIT_TRANSACTIONS ON`, and no ambient transaction is current. Each verification checks this
before it creates anything in the database. It refuses with `InvalidOperationException` and leaves
the transaction as it was.

Use the login that the application runs with, which tenant row security verifies too:

| Database | The login needs |
| --- | --- |
| PostgreSQL | `TEMPORARY` on the database, which every role has by default, and a connection that can write, so not one to a hot standby. No `CREATE` on a schema and no right on the table |
| SQL Server | `VIEW DEFINITION` on the table, which a restricted login often lacks |
| SQLite | Nothing. A file opened read-only works, but `PRAGMA query_only` refuses temporary tables, and the verification fails with the driver's exception |

A lane's login needs only `SELECT` on `pg_stat_activity`, which every role has unless it was revoked.
Tenant row security needs `TEMPORARY` too, and
[what its verifier
needs](../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)
beside it.

When a right in the table above is missing, the call throws an `InvalidOperationException` that
names it. The comparison of a table on a read-only PostgreSQL connection throws one too. When
another right that tenant row security needs is missing, the call throws the driver's exception, as
for any other failure.

On SQL Server:

- Without `VIEW DEFINITION`, the server hides the text of checks, defaults and index filters, so the
  verification refuses to run.
- A login with no permission on a table, or with `VIEW DEFINITION` denied, can't see that the table exists,
  and the verification reports the table as not found. It follows no synonym and reports one as not found
  too.
- The database needs compatibility level 110 or higher, because the verification uses
  `STRING_AGG … WITHIN GROUP`. Below that, it throws an `InvalidOperationException` that names the
  database's level.

A verification reads the catalog, not the rows, so its cost doesn't grow with the table. It changes
nothing in your schema, and what it creates for the comparison is temporary and rolled back.

- On PostgreSQL and SQL Server it waits while an uncommitted migration changes its table, and on SQL
  Server not for one that changes other tables.
- On SQLite in WAL mode, which EF sets when it creates a database, it waits for no writer and holds none
  up. In another journal mode it reads as any reader does: beside a writer that holds the exclusive lock
  it fails as busy after the timeout, and a writer's commit can fail the same way beside it.

## What a verification reports

A difference is one line of the exception's message:

```text
Gloaming storage verification failed:
- outbox table billing.outbox: column last_redriven_at is missing; expected timestamp with time zone.
- outbox table billing.outbox: index is missing: USING btree (available_at, queued_at, message_id) WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NULL)).
```

A missing column together with a column that is not in the DDL text usually means a rename: rename the
old column and keep its data.

A verification looks in one direction, from the DDL text to the live table. The lists below hold for every
family. A family's page adds what it accepts or requires beyond them.

Whether two names are the same follows the database's rule, by which the stores' statements find
their columns, and not a rule of the verification:

| Database | Names that are the same |
| --- | --- |
| PostgreSQL | Identical ones |
| SQLite | Those that differ only in the case of ASCII letters |
| SQL Server | Those that the server holds equal under the collation of the database's catalog, which can ignore case, accents or width |

So on SQL Server a table with the column `Causation_Id` passes where the catalog ignores case, and
lacks `causation_id` where it doesn't.

The text of a check or an index filter keeps each name as that text spelled it. Two such texts are equal
when they differ only in the spelling of names that the catalog holds equal; everything else, such as a
string in it, is compared exactly. The verification doesn't read T-SQL in general: it finds the names in the
form in which SQL Server 2022 and 2025 store such a text, each name in brackets and each string in single
quotes. A text in another form is compared as it is. A check, or an index with a filter, whose text differs
is reported as missing, with the definition that is expected.

A unique index, check, trigger or policy can refuse a write, whether it is your own or one left from an
earlier version, and no verification reports it. Drop what a changed definition replaces.

### PostgreSQL

| | |
| --- | --- |
| Reported | A missing table or column; another type, length, collation, nullability or default; a missing or different primary key, foreign key, check or index; a check that is `NOT VALID` or `NOT ENFORCED`; a `NOT NULL` constraint that the DDL text needs and that is `NOT VALID`, so that rows from before it can lack the value; an invalid index; a column of your own that is `NOT NULL` without a default, also when only its domain is, because the stores' inserts leave it out |
| Accepted | Your other columns, indexes and constraints; other names for constraints and indexes; a unique constraint in place of a unique index, unless it is deferrable; storage parameters such as `fillfactor` |
| Not seen | Grants, row-level security and policies (only [a registration of tenant row security](#tenant-row-security) checks them, for the tables its model selects), triggers and rules, rows, and whether a table is `UNLOGGED` |

### SQL Server

| | |
| --- | --- |
| Reported | A missing table or column; another type, length, collation, nullability or default; a missing or different primary key, foreign key, check or index, including an index's included columns, its filter and whether it is clustered; a check or foreign key that is disabled or not trusted; a disabled index; a key or unique index with `IGNORE_DUP_KEY = ON`, which drops a duplicate row instead of refusing it; a column of your own that is `NOT NULL` without a default, because the stores' inserts leave it out |
| Accepted | Your other columns, indexes and constraints, also a `rowversion` or `IDENTITY` column; other names for constraints and indexes; a masked column, from which a login without `UNMASK` reads masked data |
| Not seen | Grants, security policies, triggers, rows, and index options such as `FILLFACTOR` and compression |

A column for which the DDL text states no collation is compared with the database's default collation,
whatever `tempdb` uses.

### SQLite

| | |
| --- | --- |
| Reported | A missing table or column; another type, collation, nullability or default; a missing or different primary key, foreign key, check or index; a primary key or unique constraint declared `ON CONFLICT` with another action than `ABORT`, which changes what a duplicate does; a foreign key declared `DEFERRABLE INITIALLY DEFERRED`, which SQLite checks only at the commit; a table that isn't `STRICT` or is `WITHOUT ROWID`; a column of your own that is `NOT NULL` without a default, because the stores' inserts leave it out |
| Accepted | Your other columns, indexes and constraints; other names for constraints and indexes; another defer clause on a foreign key, under which SQLite still checks it at once; a unique index in place of a unique constraint, because SQLite can't add a unique constraint to an existing table; a stated `COLLATE BINARY`, which is the default |
| Not seen | Triggers, rows, an `ON CONFLICT` clause on `NOT NULL`, and `PRAGMA` settings such as `foreign_keys` and `journal_mode` |

SQLite stores a check or an index predicate only as the text it was written in. The verification
compares that text without regard to quotes around names, spacing, comments and, outside string
literals, the case of ASCII letters. A check rewritten to mean the same in other words is reported,
so keep the wording of the DDL text.

## For storage packages

The types for storage packages are in `StorageAuthoring` namespaces. They are not extension points for
other libraries, and can change in any release together with Gloaming's storage packages.

A storage package gives its DDL text, written for a temporary table. The verification begins a
transaction, creates the temporary table, reads both tables from the catalog, compares them and rolls
back. So it compares with the DDL text and no other description of a table.

```csharp
var verification = new PostgresTableVerification(
    "outbox", table.Schema, table.Name,
    CreateOutboxTableSql(new StorageTable(PostgresTableVerification.ExpectedSchema, "expected")),
    expectedTable: "expected")
{
    TightenableColumns = ["tenant_key"], // The application may make this column NOT NULL.
};
await StorageVerifications.VerifyAsync([verification], connection, cancellationToken);
```

`TightenableColumns`, and `NamedIndexes` on SQL Server, hold what differs from
[the lists above](#what-a-verification-reports) for one table.

`ReferencedSchema` and `ReferencedTable` name the live table that a foreign key must reference. SQL Server gives
a temporary table no foreign key, so there `ForeignKeyColumns` declares the key too, and the live one is compared
with that instead of the DDL text.

`StorageVerifications.VerifyAsync` runs each verification in turn on one connection and writes the one
message. It runs a verification also when an earlier one had the same name, because a name doesn't always
identify one: table `c` in schema `a.b` and table `b.c` in schema `a` share theirs.
