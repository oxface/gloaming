# Gloaming.Messaging.EntityFrameworkCore.SqlServer

An EF Core mapping of the SQL Server Messaging tables, for migrations only: `dotnet ef migrations add`
creates the tables that [Gloaming.Messaging.SqlServer](../Gloaming.Messaging.SqlServer/README.md#tables)
writes, and after a Gloaming update writes the change.

## When to use it

Your application uses the SQL Server Messaging stores and has EF Core migrations. Without this package you
copy the DDL text into a migration and write each later change by hand. That is supported too, and is the
way for an application without EF.

## Install

```bash
dotnet add package Gloaming.Messaging.EntityFrameworkCore.SqlServer
```

It brings `Gloaming.Messaging`, `Gloaming.AdoNet.SqlServer` and EF Core's SQL Server provider, because only the
provider can describe a clustered index, a nonclustered key and included columns. The stores do not
reference this package.

## Example

Call one method for each table that the module uses, with the `StorageTable` that you pass to the stores:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigureSqlServerOutboxTable(new StorageTable("app", "outbox"));
}
```

## Guides

- [Gloaming's tables in your EF migrations](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md):
  [after an update](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#after-a-gloaming-update),
  [renaming a table](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-rename-or-move-a-table),
  [tables you already have](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-already-have-the-table)
  and [what EF does not see](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#what-ef-does-not-see).
- [Gloaming.Messaging.SqlServer](../Gloaming.Messaging.SqlServer/README.md): the stores that write the tables, and
  [how to verify the tables](../Gloaming.Messaging.SqlServer/README.md#verifying-the-tables).

## Names and limits

| Method | Table, as in `SqlServerMessagingSchema` | Entity name |
| --- | --- | --- |
| `ConfigureSqlServerOutboxTable(table)` | `CreateOutboxTableSql` | `Gloaming.Outbox:schema.name` |
| `ConfigureSqlServerInboxTable(table)` | `CreateInboxTableSql` | `Gloaming.Inbox:schema.name` |
| `ConfigureSqlServerDueIntentTable(table)` | `CreateDueIntentTableSql` | `Gloaming.DueIntent:schema.name` |
| `ConfigureSqlServerWorkflowTable(table)` | `CreateWorkflowTableSql` | `Gloaming.Workflow:schema.name` |

The migration creates the same columns, defaults, constraints and indexes as the DDL text, under the same
names.

- **No temporary table.** The methods reject a table's name that starts with `#` with an `ArgumentException`:
  SQL Server makes such a table temporary, so a migration would report success and leave no table. A
  schema's name may start with `#`.
- **One database.** Call only the mapping methods for the database that this context uses: EF does not
  always report one for another database, and can then write SQL that yours refuses, or tables that
  differ from the DDL text.
- **Names that clash.** A constraint's name holds the table's name, with a `)` for every `]`, cut where the
  whole would be longer than 128 UTF-16 code units, and never inside a surrogate pair. In one schema, the
  migration fails with error 2714 when the constraint names of two tables are equal. Compare the two table
  names with every `]` read as `)`, as the database compares names. They clash if they are equal, if both name
  an outbox or inbox and share their first 102 UTF-16 code units, if both name a workflow table and share
  their first 109, if one names a due-intent table, the other a due-intent table, outbox or inbox, and they
  share their first 117, or if one names a workflow table, the other any other table, and they share their
  first 125, because every table has a `pk_` name. If the cut splits a surrogate pair in both names, one fewer
  common unit is enough. Choose other names.
- **Your conventions.** A precision, length, collation or converter that your `ConfigureConventions`
  gives every property of a type doesn't change these tables, and neither does
  `UseNamedDefaultConstraints`. `HaveAnnotation` does, so set such an annotation per entity instead. A
  convention class or a loop of your own that sets every column does too; leave out the entities in the
  table above there. The migration's C# may show your precision or length beside a column's type. The
  type wins, so the SQL is the same.
- **No row class and no `DbSet`.** The stores write the rows with SQL on your transaction, so EF's
  change tracking, query filters and save interceptors don't see them. EF can reach the rows through
  `Set<Dictionary<string, object>>("Gloaming.Outbox:app.outbox")`, but writing them that way is not
  supported. For a read model of your own, map a class in a separate context.

## What the logins need

The login that applies the migrations needs `CREATE TABLE` in the database and `ALTER` on the
schema. If the schema is missing, EF creates it, which needs `CREATE SCHEMA`. EF's history table
needs the same `ALTER` on its own schema, and the login reads and writes that table.

The login that verifies a table needs `VIEW DEFINITION` on it, as
[the stores' page says](../Gloaming.Messaging.SqlServer/README.md#verifying-the-tables). The login of the
migrations has that already through `ALTER` on the schema; your application's own login usually doesn't.
