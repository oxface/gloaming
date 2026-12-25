# SQL Server Messaging tables in EF migrations

An EF Core mapping of the tables that
[Gloaming.Messaging.SqlServer](../Gloaming.Messaging.SqlServer/README.md#tables) writes, for
migrations only. With it, `dotnet ef migrations add` creates the tables, and after a Gloaming update
writes the change. Without it, you copy the DDL text into a migration and write each change by hand;
that stays supported, and is the way for an application without EF.

```bash
dotnet add package Gloaming.Messaging.EntityFrameworkCore.SqlServer
```

The package references `Gloaming.Messaging` and EF Core's SQL Server provider, because only the
provider can describe a clustered index, a nonclustered key and included columns. No storage package
references this one.

## Map the tables

Call one method for each table that the module uses:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigureSqlServerOutboxTable(new StorageTable("app", "outbox"));
}
```

| Method | Table, as in `SqlServerMessagingSchema` | Entity name |
| --- | --- | --- |
| `ConfigureSqlServerOutboxTable(table)` | `CreateOutboxTableSql` | `Gloaming.Outbox:schema.name` |
| `ConfigureSqlServerInboxTable(table)` | `CreateInboxTableSql` | `Gloaming.Inbox:schema.name` |
| `ConfigureSqlServerWorkflowTable(table)` | `CreateWorkflowTableSql` | `Gloaming.Workflow:schema.name` |

Call only the mapping methods for the database that this context uses: EF does not always report one
for another database, and can then write SQL that yours refuses, or tables that differ from the DDL
text.

Pass the `StorageTable` that you pass to the stores.

The migration creates the same columns, defaults, constraints and indexes as the DDL text, under the
same names. Only the order of the columns differs, because EF sorts them by name; Gloaming's SQL
names every column. A
[test](../tests/MessagingEntityFrameworkCoreSqlServer.IntegrationTests/MappedTableTests.cs) compares
the two in SQL Server's catalog.

A precision, length, collation or converter that your `ConfigureConventions` gives every property of
a type doesn't change these tables, and neither does `UseNamedDefaultConstraints`. `HaveAnnotation`
does, so set such an annotation per entity instead. A convention class or a loop of your own that
sets every column does too; leave out the entities in the table above there. The migration's C# may
still show your precision or length beside a column's type. The type wins, so the SQL is the same.

A constraint's name holds the table's name, without a `]` and cut where the whole would be longer
than 128 characters. If two tables in one schema have names that differ only after about 100
characters, or only by a `]`, their constraints get equal names and the migration fails with error
2714; choose other names.

The mapping has no row class and no `DbSet`. Gloaming keeps writing the rows with SQL on your
transaction, so EF's change tracking, query filters and save interceptors don't see them. EF can
reach the rows through `Set<Dictionary<string, object>>("Gloaming.Outbox:app.outbox")`, but writing
them that way is not supported. For a read model of your own, map a class in a separate context.

## What the logins need

The login that applies the migrations needs `CREATE TABLE` in the database and `ALTER` on the
schema. If the schema is missing, EF creates it, which needs `CREATE SCHEMA`. EF's history table
needs the same `ALTER` on its own schema, and the login reads and writes that table.

The login that calls `Verify…TableAsync` needs `VIEW DEFINITION` on the table, as
[the storage package says](../Gloaming.Messaging.SqlServer/README.md#verifying-the-tables). The
login of the migrations has that already through `ALTER` on the schema; your application's own login
usually doesn't.

## After a Gloaming update

Run `dotnet ef migrations add`, read the migration and apply it. Before you add it, EF's `Migrate`
throws for the pending model change.

A column that a later version renames keeps its property name in the mapping, so EF renames the
column and keeps its data.

If you rename a table yourself, by passing another name, EF drops the old table and creates a new
one, because the entity is named after its table. Replace the generated operations with
`migrationBuilder.RenameTable(...)`, and rename its key, checks and defaults with `sp_rename` as the
generated ones are named. Another schema is a move that EF writes correctly.

## If you already have the tables

EF compares the model with its own snapshot, not with the database. An application whose tables came
from the DDL text starts with an emptied migration:

1. Check that each table is the one of this version, with
   [`Verify…TableAsync`](../Gloaming.Messaging.SqlServer/README.md#verifying-the-tables), and change
   what it reports.
2. Add the `ConfigureSqlServer…` calls and run `dotnet ef migrations add MapMessagingTables`.
3. In that migration, delete the operations for these tables from `Up` and from `Down`. Keep the
   snapshot and the designer file.

The next Gloaming update then gives a migration with only its change. Keep the older migration that
holds the DDL text, because a new database still gets its tables from it.

A later migration changes a key, check, default or index by its name, and the verification accepts
other names. If you named one yourself, or if the table came from a development version whose DDL
text had no names, so that SQL Server made them up (`PK__outbox__…`), give it the name in the
operations you deleted, with `sp_rename`.

The names that SQL Server makes up can differ in every database, so a name copied from yours may
fail in the next one. This query lists them:

```sql
SELECT o.name, COL_NAME(d.parent_object_id, d.parent_column_id) AS default_of,
    OBJECT_DEFINITION(o.object_id) AS definition
FROM sys.objects o LEFT JOIN sys.default_constraints d ON d.object_id = o.object_id
WHERE o.parent_object_id = OBJECT_ID('app.outbox');
```

Let the migration look each one up by what is the same everywhere: a check by its definition, a
default by its column, and the key as the only one in `sys.key_constraints`. For a check:

```sql
DECLARE @name nvarchar(300) = (SELECT 'app.' + QUOTENAME(name) FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID('app.outbox') AND definition = '([attempts]>=(0))');
EXEC sp_rename @name, 'ck_outbox_attempts', 'OBJECT';
```

## What EF does not see

A change made by hand, such as a dropped index, stays invisible to EF: it reports no pending change
and `Migrate` succeeds. The verification reads the live table and reports the difference. Run it in
a test or a deployment step also when EF creates your tables.
