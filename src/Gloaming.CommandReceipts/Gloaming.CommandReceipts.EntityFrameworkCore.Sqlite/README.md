# Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite

An EF Core mapping of the SQLite command receipts table, for migrations only: `dotnet ef migrations add`
creates the table that
[Gloaming.CommandReceipts.Sqlite](../Gloaming.CommandReceipts.Sqlite/README.md#the-table) writes, and
after a Gloaming update writes the change.

## When to use it

Your application uses the SQLite receipt store and has EF Core migrations. Without this package you copy
the DDL text into a migration and write each later change by hand. That is supported too, and is the way
for an application without EF.

**On SQLite, EF can lose a row that another process writes during a migration.** Read
[when a migration rebuilds a table](#when-a-migration-rebuilds-a-table) before you apply an upgrade.

## Install

```bash
dotnet add package Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite
```

It brings EF Core Relational and
[Gloaming.EntityFrameworkCore.Sqlite](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md),
which holds `UseSqliteStrictTables()` and brings EF's SQLite provider without SQLite itself, the compiled
library, so that you choose it. An application that references `Microsoft.EntityFrameworkCore.Sqlite` has
one. The receipt store does not reference this package.

## Example

Call the method once for each receipts table, with the schema and the name that you pass to the store,
and `UseSqliteStrictTables()` on the options:

```csharp
using Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite;
using Gloaming.EntityFrameworkCore.Sqlite;

protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
    optionsBuilder.UseSqlite(connectionString).UseSqliteStrictTables();

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigureSqliteCommandReceiptTable("main", "command_receipts");
}
```

## Guides

- [Gloaming's tables in your EF migrations](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md):
  [after an update](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#after-a-gloaming-update),
  [renaming the table](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-rename-or-move-a-table),
  [a table you already have](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-already-have-the-table)
  and [what EF does not see](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#what-ef-does-not-see).
- [Gloaming.EntityFrameworkCore.Sqlite](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md):
  [where to call `UseSqliteStrictTables()`](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#where-to-make-the-call),
  and how to [repair a table that is not `STRICT`](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#a-table-that-is-not-strict).
- [Gloaming.CommandReceipts](../README.md): how the receipts work.

## Names and limits

The table's name can be left out where it is `command_receipts`, as in the store's constructor. The
entity is named `Gloaming.CommandReceipt:main.table`.

The migration creates the same columns and constraints as the DDL text, in a `STRICT` table. EF also
gives the key a name, which the DDL text doesn't.

- **`UseSqliteStrictTables()` is required.** Without the call the mapping method throws
  `InvalidOperationException` while EF builds the model. One call serves the tables of every Gloaming
  mapping package in the context.
- **Schema and name.** The schema must be `main`, because EF's SQLite provider has no schemas; for a
  table in an attached database, use the DDL text. A name that starts with `sqlite_` is reserved by
  SQLite. Both throw `ArgumentException`.
- **One database.** Call only the mapping method for the database that this context uses, and
  `UseSqliteStrictTables()` only when that is SQLite: EF does not always report either mistake, and can
  then write SQL that your database refuses, or a table that differs from the DDL text.
- **Your conventions.** A length, precision, collation or converter that your `ConfigureConventions`
  gives every property of a type doesn't change this table. `HaveAnnotation` does, so set such an
  annotation per entity instead. A convention class or a loop of your own that sets every column does
  too; leave out this entity there.
- **No row class and no `DbSet`.** The store writes the rows with SQL on your transaction, so EF's
  change tracking, query filters and save interceptors don't see them. EF can reach the rows through
  `Set<Dictionary<string, object>>("Gloaming.CommandReceipt:main.command_receipts")`, but writing them
  that way is not supported. For a read model of your own, map a class in a separate context.

## When a migration rebuilds a table

For many changes, such as another check or a column that becomes optional, EF rebuilds the table: it
copies the rows to a new one and drops the old. **A rebuild is not one transaction**, so a receipt that
another process writes in between is lost, and a repeated command then runs again. The page of
`UseSqliteStrictTables()` says
[how to see it beforehand, how to apply such a migration](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#when-a-migration-rebuilds-a-table)
and what happens to what you added by hand.
