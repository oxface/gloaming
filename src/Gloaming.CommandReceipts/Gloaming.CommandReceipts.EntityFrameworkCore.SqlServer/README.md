# SQL Server command receipts table in EF migrations

An EF Core mapping of the table that
[Gloaming.CommandReceipts.SqlServer](../Gloaming.CommandReceipts.SqlServer/README.md#setup) writes,
for migrations only. With it, `dotnet ef migrations add` creates the table, and after a Gloaming
update writes the change. Without it, you copy the DDL text into a migration and write each change
by hand; that stays supported, and is the way for an application without EF.

```bash
dotnet add package Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer
```

The package references EF Core Relational and no other Gloaming package. Your context supplies the
SQL Server provider, and the receipt store does not reference this package.

## Map the table

Call the method once for each receipts table, with the schema and the name that you pass to the
store:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigureSqlServerCommandReceiptTable("app", "command_receipts");
}
```

The table's name can be left out where it is `command_receipts`, as in the store's constructor. The
entity is named `Gloaming.CommandReceipt:schema.table`.

Call only the mapping method for the database that this context uses: EF does not report one for
another database, and can then write SQL that yours refuses, or a table that differs from the DDL
text.

The migration creates the same columns and constraints as the DDL text, under the same names. A
[test](../tests/Behaviour/MappedTableBehaviour.cs) compares the two in SQL Server's catalog.

A precision, length, collation or converter that your `ConfigureConventions` gives every property of
a type doesn't change this table. `HaveAnnotation` does, so set such an annotation per entity
instead. A convention class or a loop of your own that sets every column does too; leave out this
entity there. The migration's C# may still show your precision or length beside a column's type. The
type wins, so the SQL is the same.

The mapping has no row class and no `DbSet`. The store keeps writing the rows with SQL on your
transaction, so EF's change tracking, query filters and save interceptors don't see them. EF can
reach the rows through
`Set<Dictionary<string, object>>("Gloaming.CommandReceipt:app.command_receipts")`, but writing them
that way is not supported. For a read model of your own, map a class in a separate context.

A constraint's name holds the table's name, cut where the whole would be longer than 128 characters.
If two tables in one schema have names that share their first 125 characters, their keys get equal
names and the migration fails with error 2714; choose other names.

## What the logins need

The login that applies the migrations needs `CREATE TABLE` in the database and `ALTER` on the
schema. If the schema is missing, EF creates it, which needs `CREATE SCHEMA`. EF's history table
needs the same `ALTER` on its own schema, and the login reads and writes that table.

The login that calls `VerifyTableAsync` needs `VIEW DEFINITION` on the table, as
[the store's page says](../Gloaming.CommandReceipts.SqlServer/README.md#setup). The login of the
migrations has that already through `ALTER` on the schema; your application's own login usually
doesn't.

## After a Gloaming update

Run `dotnet ef migrations add`, read the migration and apply it. Before you add it, EF's `Migrate`
throws for the pending model change.

A column that a later version renames keeps its property name in the mapping, so EF renames the
column and keeps its data.

If you rename the table yourself, by passing another name, EF drops the old table with its receipts
and creates a new one, because the entity is named after its table. Replace the generated operations
with `migrationBuilder.RenameTable(...)`, and rename its key and check with `sp_rename` as the
generated ones are named. Another schema is a move that EF writes correctly. The store's
[lock](../Gloaming.CommandReceipts.SqlServer/README.md#v1-application-lock) leaves out the schema and
the name, but a writer with the old name fails after either change.

## If you already have the table

EF compares the model with its own snapshot, not with the database.

If your context already maps the table to a class of your own, replace that mapping with the call in
one change and read the migration. With the same table name and column names EF alters the table and
keeps its rows; where only the constraint names differed, it drops the key and the check and adds
them under the new names.

If the table came from the DDL text, start with an emptied migration:

1. Check that the table is the one of this version, with
   [`VerifyTableAsync`](../Gloaming.CommandReceipts.SqlServer/README.md#setup), and change what it
   reports.
2. Add the `ConfigureSqlServerCommandReceiptTable` call and run
   `dotnet ef migrations add MapCommandReceipts`.
3. In that migration, delete the operations for this table from `Up` and from `Down`. Keep the
   snapshot and the designer file.

The next Gloaming update then gives a migration with only its change. Keep the older migration that
holds the DDL text, because a new database still gets its table from it. If you gave the key or the
check a name of your own, rename it to the one in the operations you deleted, because a later
migration changes them by name.

## What EF does not see

A change made by hand, such as a dropped check, stays invisible to EF: it reports no pending change
and `Migrate` succeeds. The verification reads the live table and reports the difference. Run it in
a test or a deployment step also when EF creates your table.
