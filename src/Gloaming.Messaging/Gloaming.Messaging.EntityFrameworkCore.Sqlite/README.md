# Gloaming.Messaging.EntityFrameworkCore.Sqlite

An EF Core mapping of the SQLite Messaging tables, for migrations only: `dotnet ef migrations add`
creates the tables that [Gloaming.Messaging.Sqlite](../Gloaming.Messaging.Sqlite/README.md#tables)
writes, and after a Gloaming update writes the change.

## When to use it

Your application uses the SQLite Messaging stores and has EF Core migrations. Without this package you
copy the DDL text into a migration and write each later change by hand. That is supported too, and is the
way for an application without EF.

**On SQLite, EF can lose a row that another process writes during a migration.** Read
[when a migration rebuilds a table](#when-a-migration-rebuilds-a-table) before you apply an upgrade.

## Install

```bash
dotnet add package Gloaming.Messaging.EntityFrameworkCore.Sqlite
```

It brings `Gloaming.Messaging`, EF Core Relational and
[Gloaming.EntityFrameworkCore.Sqlite](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md),
which holds `UseSqliteStrictTables()` and brings EF's SQLite provider without SQLite itself, the compiled
library, so that you choose it. An application that references `Microsoft.EntityFrameworkCore.Sqlite` has
one. The stores do not reference this package.

## Example

Call one method for each table that the module uses, with the `StorageTable` that you pass to the stores,
and `UseSqliteStrictTables()` on the options:

```csharp
using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;

protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
    optionsBuilder.UseSqlite(connectionString).UseSqliteStrictTables();

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigureSqliteOutboxTable(new StorageTable("main", "outbox"));
}
```

## Guides

- [Gloaming's tables in your EF migrations](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md):
  [after an update](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#after-a-gloaming-update),
  [renaming a table](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-rename-or-move-a-table),
  [tables you already have](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-already-have-the-table)
  and [what EF does not see](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#what-ef-does-not-see).
- [Gloaming.EntityFrameworkCore.Sqlite](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md):
  [where to call `UseSqliteStrictTables()`](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#where-to-make-the-call),
  and how to [repair a table that is not `STRICT`](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#a-table-that-is-not-strict).
- [Gloaming.Messaging.Sqlite](../Gloaming.Messaging.Sqlite/README.md): the stores that write the tables, and
  [how to verify the tables](../Gloaming.Messaging.Sqlite/README.md#verifying-the-tables).

## Names and limits

| Method | Table, as in `SqliteMessagingSchema` | Entity name |
| --- | --- | --- |
| `ConfigureSqliteOutboxTable(table)` | `CreateOutboxTableSql` | `Gloaming.Outbox:main.name` |
| `ConfigureSqliteInboxTable(table)` | `CreateInboxTableSql` | `Gloaming.Inbox:main.name` |
| `ConfigureSqliteDueIntentTable(table)` | `CreateDueIntentTableSql` | `Gloaming.DueIntent:main.name` |
| `ConfigureSqliteContributionTables(sets, contributions)` | `CreateContributionTablesSql` | `Gloaming.ContributionSet:main.name` and `Gloaming.Contribution:main.name` |
| `ConfigureSqliteRecurringIntentTable(table)` | `CreateRecurringIntentTableSql` | `Gloaming.RecurringIntent:main.name` |
| `ConfigureSqliteWorkflowTable(table)` | `CreateWorkflowTableSql` | `Gloaming.Workflow:main.name` |

The migration creates the same columns, defaults, constraints and indexes as the DDL text, in `STRICT`
tables. EF also gives each key a name, which the DDL text doesn't.

- **`UseSqliteStrictTables()` is required.** Without the call each method above throws
  `InvalidOperationException` while EF builds the model. One call serves the tables of every Gloaming
  mapping package in the context.
- **A table that is not `STRICT`** works, but it also stores a value of a wrong type. An `available_at`
  that another writer stores as a date text, for example, is never due, so that message is never sent.
  The [verification](../Gloaming.Messaging.Sqlite/README.md#verifying-the-tables) reports such a table.
- **Schema and name.** The schema must be `main`, because EF's SQLite provider has no schemas; for a
  table in an attached database, use the DDL text. A name that starts with `sqlite_` is reserved by
  SQLite. Both throw `ArgumentException`.
- **One database.** Call only the mapping methods for the database that this context uses, and
  `UseSqliteStrictTables()` only when that is SQLite: EF does not always report either mistake, and can
  then write SQL that your database refuses, or tables that differ from the DDL text.
- **Your conventions.** A length, precision, collation or converter that your `ConfigureConventions`
  gives every property of a type doesn't change these tables. `HaveAnnotation` does, so set such an
  annotation per entity instead. A convention class or a loop of your own that sets every column does
  too; leave out the entities in the table above there.
- **No row class and no `DbSet`.** The stores write the rows with SQL on your transaction, so EF's
  change tracking, query filters and save interceptors don't see them. EF can reach the rows through
  `Set<Dictionary<string, object>>("Gloaming.Outbox:main.outbox")`, but writing them that way is not
  supported. For a read model of your own, map a class in a separate context.

## When a migration rebuilds a table

For many changes, such as a dropped column, another default or a new check, EF rebuilds the table: it
copies the rows to a new one and drops the old. **A rebuild is not one transaction**, so what another
process writes in between is lost: a new message or receipt disappears, a message that was just
dispatched is sent again, and an inbox message that was just processed is handled again. The page of
`UseSqliteStrictTables()` says
[how to see it beforehand, how to apply such a migration](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#when-a-migration-rebuilds-a-table)
and what happens to what you added by hand.
