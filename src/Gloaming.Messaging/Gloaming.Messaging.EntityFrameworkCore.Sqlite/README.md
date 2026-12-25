# SQLite Messaging tables in EF migrations

An EF Core mapping of the tables that
[Gloaming.Messaging.Sqlite](../Gloaming.Messaging.Sqlite/README.md#tables) writes, for migrations
only. With it, `dotnet ef migrations add` creates the tables, and after a Gloaming update writes the
change. Without it, you copy the DDL text into a migration and write each change by hand; that stays
supported, and is the way for an application without EF.

```bash
dotnet add package Gloaming.Messaging.EntityFrameworkCore.Sqlite
```

The package references `Gloaming.Messaging`, EF Core Relational and
[Gloaming.EntityFrameworkCore.Sqlite](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md),
which holds `UseSqliteStrictTables()` and brings EF's SQLite provider without a native SQLite
library, so that you choose the library. An application that references
`Microsoft.EntityFrameworkCore.Sqlite` has one. No storage package references this one.

Read [when a migration rebuilds a table](#when-a-migration-rebuilds-a-table) before you apply an
upgrade: on SQLite, EF can lose a row that another process writes meanwhile.

## Map the tables

Call one method for each table that the module uses, and `UseSqliteStrictTables()` on the options:

```csharp
using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;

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

The DDL text creates `STRICT` tables, in which SQLite refuses a value of a wrong type. EF needs
`UseSqliteStrictTables()` for that, and **without the call each method above throws
`InvalidOperationException`** while EF builds the model. One call serves the tables of every
Gloaming mapping package in the context.
[Its page](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#where-to-make-the-call)
says where to make it, what it means for a SQL generator of your own, and how to
[repair a table that is not `STRICT`](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#a-table-that-is-not-strict).

Such a table works, but an `available_at` that another writer stores as a date text, for example, is
never due, so that message is never sent.
[`Verify…TableAsync`](../Gloaming.Messaging.Sqlite/README.md#verifying-the-tables) reports the
table.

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

For many changes, such as a dropped column, another default or a new check, EF rebuilds the table:
it copies the rows to a new one and drops the old. The table stays `STRICT` and keeps its rows. **A
rebuild is not one transaction**, so what another process writes in between is lost: a new message
or receipt disappears, a message that was just dispatched is sent again, and an inbox message that
was just processed is handled again.

[When a migration rebuilds a table](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#when-a-migration-rebuilds-a-table)
says how to see it beforehand, how to apply such a migration and what happens to what you added by
hand.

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
