# Gloaming.EntityFrameworkCore.Sqlite

One call on a context's options, `UseSqliteStrictTables()`, with which EF Core migrations create the
SQLite tables of Gloaming's mapping packages as [`STRICT`](https://www.sqlite.org/stricttables.html)
tables.

## When to use it

Your context maps tables of Gloaming on SQLite, with one of the packages below. In a `STRICT` table SQLite
refuses a value of a wrong type, and EF has no setting for it. One call serves all of these tables in a
context.

## Install

The mapping packages bring it:

- [Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite](../../Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite/README.md)
- [Gloaming.Messaging.EntityFrameworkCore.Sqlite](../../Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md)

To reference it directly:

```bash
dotnet add package Gloaming.EntityFrameworkCore.Sqlite
```

It references EF's SQLite provider, because it extends the provider's SQL generator, and no other
Gloaming package. The reference is to `Microsoft.EntityFrameworkCore.Sqlite.Core`, which comes without
SQLite itself, the compiled library, so that you choose it. An application that references
`Microsoft.EntityFrameworkCore.Sqlite` has one.

## Example

```csharp
using Gloaming.EntityFrameworkCore.Sqlite;

protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
    optionsBuilder.UseSqlite(connectionString).UseSqliteStrictTables();
```

## Guides

- [Gloaming's tables in your EF migrations](../docs/mapped-tables.md): what to do after a Gloaming
  update, for a table you already have and for one you rename.
- [Where to make the call](#where-to-make-the-call),
  [a table that is not `STRICT`](#a-table-that-is-not-strict) and
  [when a migration rebuilds a table](#when-a-migration-rebuilds-a-table), below.

## Where to make the call

`UseSqliteStrictTables()` replaces EF's `IMigrationsSqlGenerator` with one that adds the word to the
mapped tables, when EF creates one and when it rebuilds one. Your own tables, all other SQL and the
migration files stay as EF writes them.

**Without the call, each mapping method for SQLite throws `InvalidOperationException`** while EF
builds the model, so `dotnet ef migrations add` stops before it writes a file. Make the call after
`UseSqlite`, wherever you build options for the context: in its registration, in an
`IDesignTimeDbContextFactory` and in tests. A context that never migrates needs it too, because EF
builds its model in the same way. Make it only in a context that uses SQLite.

Two limits come from EF's `ReplaceService`, which the call uses:

- EF keeps one replacement of a service. If you replace `IMigrationsSqlGenerator` too, the last
  call wins and the other one is silently lost. To use a generator of your own, make this call
  first and yours after it. Your generator then adds ` STRICT` to the `CREATE TABLE` of each table
  whose entity has the annotation `Gloaming:SqliteStrict`, also when EF creates it as
  `ef_temp_<table>`.
- If you build EF's internal service provider yourself, with `UseInternalServiceProvider`, EF throws
  `InvalidOperationException` when the context is first used. Use the DDL text of the storage
  packages there.

## A table that is not STRICT

Such a table works, but accepts a value of a wrong type from another writer. EF doesn't report it.
The storage package's `Verify…TableAsync` does, as `table option is missing: STRICT`. To repair it,
add an empty migration with one line for each table. EF then
[rebuilds](#when-a-migration-rebuilds-a-table) the table as a `STRICT` one:

```csharp
migrationBuilder.AlterTable(name: "outbox");
```

A row with a value of a wrong type stops that migration with an error and nothing is changed.
Correct the row and run the migration again.

## When a migration rebuilds a table

SQLite can add or rename a column and change an index in place. For any other change, such as a
dropped column, another default or a new check, EF rebuilds the table: it creates `ef_temp_outbox`,
copies the rows, drops `outbox` and renames the new table. A mapped table stays `STRICT` and keeps
its rows.

**A rebuild is not one transaction.** EF commits the copy before it drops the old table. This is so
for every table that EF rebuilds on SQLite, not only for Gloaming's:

- **What another process writes in between is lost.** Its transaction commits, into the table that
  EF then drops, and nothing reports it. A new row disappears, and a changed row goes back to what
  it was.
- **A process that ends in between leaves half a migration.** The next `Migrate` waits without end
  for the lock that EF keeps in `__EFMigrationsLock`. Without that lock it can fail on what the
  first run already changed.

To see beforehand whether a migration rebuilds a table, script it and look for `ef_temp_`:

```bash
dotnet ef migrations script <last-applied-migration>
```

If it does:

1. Stop every process that writes to the database, workers included. An application that migrates at
   startup must do so before its own workers start, and in one process only. If you can't be sure
   that every writer has stopped, [keep the database locked](#keep-the-database-locked) as well.
2. Copy the database with SQL, on any connection: `VACUUM INTO 'copy.db'`. Don't copy the file: EF
   creates databases in WAL mode, where committed rows can still be in `app.db-wal`.
3. Apply the migration.

If the migration is interrupted, put the copy back:

1. Delete `app.db` together with `app.db-wal`, `app.db-shm` and `app.db-journal`, as far as they
   exist. SQLite would apply a leftover one to the copy.
2. Put the copy in place as `app.db`. A copy made this way is not in WAL mode; to have it again, run
   `PRAGMA journal_mode = WAL` once.
3. Apply the migration again.

### Keep the database locked

Migrate from your own code on a connection that keeps the database locked. Another writer then gets
`database is locked` instead of losing its row:

```csharp
// The connection string has Pooling=False: a pooled connection would keep the lock after its close.
await context.Database.OpenConnectionAsync();
await context.Database.ExecuteSqlRawAsync("PRAGMA locking_mode = EXCLUSIVE");
await context.Database.MigrateAsync();
await context.Database.CloseConnectionAsync();
```

In WAL mode the migration itself fails with that error, after the command timeout, while another
connection has the database open. The lock does not help against an interrupted migration, and
`dotnet ef database update` can't take it.

### What you added by hand

EF builds the new table from the model. A column, index or trigger that you added to a mapped table
by hand is gone after a rebuild, with the column's data. Add columns and indexes through the entity
instead, as in `modelBuilder.Entity("Gloaming.Outbox:main.outbox")`, and create a trigger again in
the next migration.

## For mapping packages

`HasSqliteStrictTable()` in the namespace `Gloaming.EntityFrameworkCore.Sqlite.CapabilityAuthoring`
marks an entity's table as a `STRICT` one, and throws in a context without the call. Applications
don't need it.
