# SQLite Messaging tables in EF migrations

An EF Core mapping of the tables that
[Gloaming.Messaging.Sqlite](../Gloaming.Messaging.Sqlite/README.md#tables) writes, for migrations
only. With it, `dotnet ef migrations add` creates the tables, and after a Gloaming update writes the
change. Without it, you copy the DDL text into a migration and write each change by hand; that stays
supported, and is the way for an application without EF.

```bash
dotnet add package Gloaming.Messaging.EntityFrameworkCore.Sqlite
```

The package references `Gloaming.Messaging` and EF's SQLite provider, because it extends the
provider's SQL generator. No storage package references this one. It references the provider as
`Microsoft.EntityFrameworkCore.Sqlite.Core`, which has no native SQLite library, so that you choose
the library. An application that references `Microsoft.EntityFrameworkCore.Sqlite` has one.

Read [when a migration rebuilds a table](#when-a-migration-rebuilds-a-table) before you apply an
upgrade: on SQLite, EF can lose a row that another process writes meanwhile.

## Map the tables

Call one method for each table that the module uses, and `UseSqliteStrictTables()` on the options:

```csharp
protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
    optionsBuilder.UseSqlite(connectionString).UseSqliteStrictTables();

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigureSqliteOutboxTable(new StorageTable("main", "outbox"));
}
```

| Method | Table, as in `SqliteMessagingSchema` | Entity name |
| --- | --- | --- |
| `ConfigureSqliteOutboxTable(table)` | `CreateOutboxTableSql` | `Gloaming.Outbox:main.name` |
| `ConfigureSqliteInboxTable(table)` | `CreateInboxTableSql` | `Gloaming.Inbox:main.name` |
| `ConfigureSqliteDueIntentTable(table)` | `CreateDueIntentTableSql` | `Gloaming.DueIntent:main.name` |
| `ConfigureSqliteContributionTables(sets, contributions)` | `CreateContributionTablesSql` | `Gloaming.ContributionSet:main.name` and `Gloaming.Contribution:main.name` |
| `ConfigureSqliteRecurringIntentTable(table)` | `CreateRecurringIntentTableSql` | `Gloaming.RecurringIntent:main.name` |
| `ConfigureSqliteWorkflowTable(table)` | `CreateWorkflowTableSql` | `Gloaming.Workflow:main.name` |

Call only the mapping methods for the database that this context uses, and `UseSqliteStrictTables()`
only when that is SQLite: EF does not always report either mistake, and can then write SQL that your
database refuses, or tables that differ from the DDL text.

Pass the `StorageTable` that you pass to the stores. Its schema must be `main`, because EF's SQLite
provider has no schemas; for a table in an attached database, use the DDL text. A name that starts
with `sqlite_` is reserved by SQLite. Both throw `ArgumentException`.

The migration creates the same columns, defaults, constraints and indexes as the DDL text. The
columns are in another order, because EF sorts them by name, and Gloaming's SQL names every column.
EF also gives each key a name, which the DDL text doesn't. A
[test](../tests/MessagingEntityFrameworkCoreSqlite.Tests/MappedTableTests.cs) compares the two in
SQLite's catalog.

A length, precision, collation or converter that your `ConfigureConventions` gives every property
of a type doesn't change these tables. `HaveAnnotation` does, so set such an annotation per entity
instead. A convention class or a loop of your own that sets every column does too; leave the
entities in the table above out of it.

The mapping has no row class and no `DbSet`. Gloaming keeps writing the rows with SQL on your
transaction, so EF's change tracking, query filters and save interceptors don't see them. EF can
reach the rows through `Set<Dictionary<string, object>>("Gloaming.Outbox:main.outbox")`, but writing
them that way is not supported. For a read model of your own, map a class in a separate context.

## STRICT tables

The DDL text creates [`STRICT`](https://www.sqlite.org/stricttables.html) tables, in which SQLite
refuses a value of a wrong type. EF has no setting for that. `UseSqliteStrictTables()` replaces EF's
`IMigrationsSqlGenerator` with one that adds the word to the mapped tables, when EF creates one and
when it rebuilds one. Your own tables, all other SQL and the migration files stay as EF writes them.

**Without the call, each method above throws `InvalidOperationException`** while EF builds the
model, so `dotnet ef migrations add` stops before it writes a file. Make the call wherever you build
options for the context: in its registration, in an `IDesignTimeDbContextFactory` and in tests. A
context that never migrates needs it too, because EF builds its model in the same way.

Two limits come from EF's `ReplaceService`, which the call uses:

- EF keeps one replacement of a service. If you replace `IMigrationsSqlGenerator` too, the last
  call wins and the other one is silently lost. To use a generator of your own, make this call
  first and yours after it. Your generator then adds ` STRICT` to the `CREATE TABLE` of each table
  whose entity has the annotation `Gloaming:SqliteStrict`, also when EF creates it as
  `ef_temp_<table>`.
- If you build EF's internal service provider yourself, with `UseInternalServiceProvider`, EF throws
  `InvalidOperationException` when the context is first used. Use the DDL text there.

A table that is not `STRICT` works, but accepts a value of a wrong type from another writer. An
`available_at` written as a date text, for example, is never due, so that message is never sent. EF
doesn't report such a table.
[`Verify…TableAsync`](../Gloaming.Messaging.Sqlite/README.md#verifying-the-tables) does, as `table
option is missing: STRICT`. To repair it, add an empty migration with one line for each table. EF
then [rebuilds](#when-a-migration-rebuilds-a-table) the table as a `STRICT` one:

```csharp
migrationBuilder.AlterTable(name: "outbox");
```

A row with a value of a wrong type stops that migration with an error and nothing is changed.
Correct the row and run the migration again.

## After a Gloaming update

Run `dotnet ef migrations add`, read the migration and apply it. Before you add it, EF's `Migrate`
throws for the pending model change.

A column that a later version renames keeps its property name in the mapping, so EF renames the
column and keeps its data.

If you rename a table yourself, by passing another name, EF drops the old table and creates a new
one, because the entity is named after its table. Replace the generated operations with
`migrationBuilder.RenameTable(...)` and a `migrationBuilder.RenameIndex(...)` for each of its
indexes.

### When a migration rebuilds a table

SQLite can add or rename a column and change an index in place. For any other change, such as a
dropped column, another default or a new check, EF rebuilds the table: it creates `ef_temp_outbox`,
copies the rows, drops `outbox` and renames the new table. The table stays `STRICT` and keeps its
rows.

**A rebuild is not one transaction.** EF commits the copy before it drops the old table. This is so
for every table that EF rebuilds on SQLite, not only for these:

- **What another process writes in between is lost.** Its transaction commits, into the table that
  EF then drops, and nothing reports it. A new message or receipt disappears. A changed row goes
  back to what it was: a message that was just dispatched is sent again, and an inbox message that
  was just processed is handled again.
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

#### Keep the database locked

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

#### What you added by hand

EF builds the new table from the model. A column, index or trigger that you added to one of these
tables by hand is gone after a rebuild, with the column's data. Add columns and indexes through the
entity instead, as in `modelBuilder.Entity("Gloaming.Outbox:main.outbox")`, and create a trigger
again in the next migration.

## If you already have the tables

EF compares the model with its own snapshot, not with the database. An application whose tables came
from the DDL text starts with an emptied migration:

1. Check that each table is the one of this version, with
   [`Verify…TableAsync`](../Gloaming.Messaging.Sqlite/README.md#verifying-the-tables), and change
   what it reports.
2. Add the `ConfigureSqlite…` calls and `UseSqliteStrictTables()`, and run
   `dotnet ef migrations add MapMessagingTables`.
3. In that migration, delete the operations for these tables from `Up` and from `Down`. Keep the
   snapshot and the designer file.

The next Gloaming update then gives a migration with only its change. Keep the older migration that
holds the DDL text, because a new database still gets its tables from it. If you gave indexes names
of your own, rename them to those in the operations you deleted, because a later migration changes
them by name.

## What EF does not see

A change made by hand, such as a dropped index, stays invisible to EF: it reports no pending change
and `Migrate` succeeds. The verification reads the live table and reports the difference. Run it in
a test or a deployment step also when EF creates your tables.
