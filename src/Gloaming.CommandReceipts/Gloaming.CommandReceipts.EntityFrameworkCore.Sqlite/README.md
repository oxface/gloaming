# SQLite command receipts table in EF migrations

An EF Core mapping of the table that
[Gloaming.CommandReceipts.Sqlite](../Gloaming.CommandReceipts.Sqlite/README.md#setup) writes,
for migrations only. With it, `dotnet ef migrations add` creates the table, and after a Gloaming
update writes the change. Without it, you copy the DDL text into a migration and write each change
by hand; that stays supported, and is the way for an application without EF.

```bash
dotnet add package Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite
```

The package references EF Core Relational and
[Gloaming.EntityFrameworkCore.Sqlite](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md),
which holds `UseSqliteStrictTables()` and brings EF's SQLite provider without a native SQLite
library, so that you choose the library. An application that references
`Microsoft.EntityFrameworkCore.Sqlite` has one. The receipt store does not reference this package.

Read [when a migration rebuilds a table](#when-a-migration-rebuilds-a-table) before you apply an
upgrade: on SQLite, EF can lose a row that another process writes meanwhile.

## Map the table

Call the method once for each receipts table, with the schema and the name that you pass to the
store, and `UseSqliteStrictTables()` on the options:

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

The table's name can be left out where it is `command_receipts`, as in the store's constructor. The
entity is named `Gloaming.CommandReceipt:main.table`.

The schema must be `main`, because EF's SQLite provider has no schemas; for a table in an attached
database, use the DDL text. A name that starts with `sqlite_` is reserved by SQLite. Both throw
`ArgumentException`.

Call only the mapping method for the database that this context uses, and `UseSqliteStrictTables()`
only when that is SQLite: EF does not always report either mistake, and can then write SQL that your
database refuses, or a table that differs from the DDL text.

The migration creates the same columns and constraints as the DDL text. EF also gives the key a
name, which the DDL text doesn't. A [test](../tests/Behaviour/MappedTableBehaviour.cs) compares the
two in SQLite's catalog.

A length, precision, collation or converter that your `ConfigureConventions` gives every property of
a type doesn't change this table. `HaveAnnotation` does, so set such an annotation per entity
instead. A convention class or a loop of your own that sets every column does too; leave out this
entity there.

The mapping has no row class and no `DbSet`. The store keeps writing the rows with SQL on your
transaction, so EF's change tracking, query filters and save interceptors don't see them. EF can
reach the rows through
`Set<Dictionary<string, object>>("Gloaming.CommandReceipt:main.command_receipts")`, but writing them
that way is not supported. For a read model of your own, map a class in a separate context.

## The STRICT table

The DDL text creates a `STRICT` table, in which SQLite refuses a value of a wrong type. EF needs
`UseSqliteStrictTables()` for that, and **without the call the method above throws
`InvalidOperationException`** while EF builds the model. One call serves the tables of every
Gloaming mapping package in the context, those of Messaging included.
[Its page](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#where-to-make-the-call)
says where to make it, what it means for a SQL generator of your own, and how to
[repair a table that is not `STRICT`](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#a-table-that-is-not-strict).

## After a Gloaming update

Run `dotnet ef migrations add`, read the migration and apply it. Before you add it, EF's `Migrate`
throws for the pending model change.

A column that a later version renames keeps its property name in the mapping, so EF renames the
column and keeps its data.

If you rename the table yourself, by passing another name, EF drops the old table with its receipts
and creates a new one, because the entity is named after its table. Replace the generated operations
with `migrationBuilder.RenameTable(...)`.

### When a migration rebuilds a table

For many changes, such as another check or a column that becomes optional, EF rebuilds the table: it
copies the rows to a new one and drops the old. The table stays `STRICT` and keeps its rows. **A
rebuild is not one transaction**, so a receipt that another process writes in between is lost, and a
repeated command then runs again.

[When a migration rebuilds a table](../../Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md#when-a-migration-rebuilds-a-table)
says how to see it beforehand, how to apply such a migration and what happens to what you added by
hand.

## If you already have the table

EF compares the model with its own snapshot, not with the database.

If your context already maps the table to a class of your own, replace that mapping with the call in
one change and read the migration. With the same table name and column names EF keeps the rows and
[rebuilds](#when-a-migration-rebuilds-a-table) the table where the constraints differ. A table that
is not `STRICT` stays so until EF rebuilds it.

If the table came from the DDL text, start with an emptied migration:

1. Check that the table is the one of this version, with
   [`VerifyTableAsync`](../Gloaming.CommandReceipts.Sqlite/README.md#setup), and change what it
   reports.
2. Add the `ConfigureSqliteCommandReceiptTable` call and `UseSqliteStrictTables()`, and run
   `dotnet ef migrations add MapCommandReceipts`.
3. In that migration, delete the operations for this table from `Up` and from `Down`. Keep the
   snapshot and the designer file.

The next Gloaming update then gives a migration with only its change. Keep the older migration that
holds the DDL text, because a new database still gets its table from it.

## What EF does not see

A change made by hand, such as a dropped check, stays invisible to EF: it reports no pending change
and `Migrate` succeeds. The verification reads the live table and reports the difference. Run it in
a test or a deployment step also when EF creates your table.
