# Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer

An EF Core mapping of the SQL Server command receipts table, for migrations only:
`dotnet ef migrations add` creates the table that
[Gloaming.CommandReceipts.SqlServer](../Gloaming.CommandReceipts.SqlServer/README.md#the-table) writes,
and after a Gloaming update writes the change.

## When to use it

Your application uses the SQL Server receipt store and has EF Core migrations. Without this package you
copy the DDL text into a migration and write each later change by hand. That is supported too, and is the
way for an application without EF.

## Install

```bash
dotnet add package Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer
```

It brings EF Core Relational and [`Gloaming.AdoNet.SqlServer`](../../Gloaming.AdoNet/README.md), and no other
Gloaming package. Your context supplies the SQL Server provider, and the receipt store does not reference this
package.

## Example

Call the method once for each receipts table, with the schema and the name that you pass to the store:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigureSqlServerCommandReceiptTable("app", "command_receipts");
}
```

## Guides

- [Gloaming's tables in your EF migrations](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md):
  [after an update](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#after-a-gloaming-update),
  [renaming the table](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-rename-or-move-a-table),
  [a table you already have](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-already-have-the-table)
  and [what EF does not see](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#what-ef-does-not-see).
- [Gloaming.CommandReceipts](../README.md): how the receipts work.

## Names and limits

The table's name can be left out where it is `command_receipts`, as in the store's constructor. The
entity is named `Gloaming.CommandReceipt:schema.table`.

The migration creates the same columns and constraints as the DDL text, under the same names.

- **One database.** Call only the mapping method for the database that this context uses: EF does not
  report one for another database, and can then write SQL that yours refuses, or a table that differs
  from the DDL text.
- **No temporary table.** The method rejects a table's name that starts with `#` with an `ArgumentException`:
  SQL Server makes such a table temporary, so a migration would report success and leave no table. A
  schema's name may start with `#`.
- **Names that clash.** A constraint's name holds the table's name, with a `)` for every `]`, cut where the
  whole would be longer than 128 UTF-16 code units, and never inside a surrogate pair. Compare the names of
  two tables in one schema with every `]` read as `)`, as the database compares names. If they are then
  equal, or share their first 110 UTF-16 code units, the migration fails with error 2714. If the cut splits a
  surrogate pair in both names, one fewer common unit is enough. Choose other names.
- **Your conventions.** A precision, length, collation or converter that your `ConfigureConventions`
  gives every property of a type doesn't change this table. `HaveAnnotation` does, so set such an
  annotation per entity instead. A convention class or a loop of your own that sets every column does
  too; leave out this entity there. The migration's C# may show your precision or length beside a
  column's type. The type wins, so the SQL is the same.
- **No row class and no `DbSet`.** The store writes the rows with SQL on your transaction, so EF's
  change tracking, query filters and save interceptors don't see them. EF can reach the rows through
  `Set<Dictionary<string, object>>("Gloaming.CommandReceipt:app.command_receipts")`, but writing them
  that way is not supported. For a read model of your own, map a class in a separate context.

To change another setting of the table, take its entity by that name. Its properties are named like the
columns, in PascalCase.

## What the logins need

The login that applies the migrations needs `CREATE TABLE` in the database and `ALTER` on the
schema. If the schema is missing, EF creates it, which needs `CREATE SCHEMA`. EF's history table
needs the same `ALTER` on its own schema, and the login reads and writes that table.

The login that verifies the table needs `VIEW DEFINITION` on it, as
[the store's page says](../Gloaming.CommandReceipts.SqlServer/README.md#the-table). The login of the
migrations has that already through `ALTER` on the schema; your application's own login usually
doesn't.
