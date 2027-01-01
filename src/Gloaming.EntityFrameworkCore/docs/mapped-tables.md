# Gloaming's tables in your EF migrations

Gloaming's stores write some tables with SQL. A mapping package adds those tables to your EF model, so
that `dotnet ef migrations add` creates and alters them. This guide has the steps that are the same for
every mapping package. The README of each one has its calls, the names it gives and its limits:

| Database | Command receipts | Messaging |
| --- | --- | --- |
| PostgreSQL | [mapping](../../Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md) | [mapping](../../Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md) |
| SQL Server | [mapping](../../Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer/README.md) | [mapping](../../Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.SqlServer/README.md) |
| SQLite | [mapping](../../Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite/README.md) | [mapping](../../Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md) |

The migration creates a table with the columns of the DDL text. Only their order differs: EF puts the
key's columns first and sorts the others by name. Gloaming's SQL names every column, so the order makes no
difference to it.

Without a mapping you copy the DDL text of the storage package into a migration and write each later
change by hand. That is supported too, and is the way for an application without EF.

## After a Gloaming update

Run `dotnet ef migrations add`, read the migration and apply it. Before you add it, EF's `Migrate`
throws for the pending model change.

A column that a later version renames keeps its property name in the mapping, so EF renames the column
and keeps its data.

On SQLite, EF rebuilds a table for many changes, and what another process writes meanwhile is lost.
Read [when a migration rebuilds a table](../Gloaming.EntityFrameworkCore.Sqlite/README.md#when-a-migration-rebuilds-a-table)
before you apply such a migration.

## If you rename or move a table

**With another table name, EF drops the old table with its rows** and creates a new one, because the
entity is named after its table. Replace the generated operations with
`migrationBuilder.RenameTable(...)`, and give what else holds the table's name the name in the
operations that EF generated. A later migration changes these by name:

| Database | Rename beside the table |
| --- | --- |
| PostgreSQL | The key, the indexes and the foreign key of a contributions table |
| SQL Server | The key, checks, defaults and the foreign key of a contributions table, with `sp_rename` |
| SQLite | The indexes, with `migrationBuilder.RenameIndex(...)` |

With another name for the table of contribution sets, EF also drops the foreign key of the contributions
table and adds it again. Leave out these two operations too: the foreign key follows the renamed table.

With another schema, EF moves the table with its rows. On SQLite the schema is always `main`.

A store finds its table by the name you give it, so one that still has the old name fails after either
change. Stop the old writers first.

## If you already have the table

EF compares the model with its own snapshot, not with the database.

### Mapped to a class of your own

Replace your mapping with Gloaming's call in one change, and read the migration. With the same table and
column names, EF alters the table and keeps its rows. Where a constraint differs, also only in its name,
EF drops it and adds the one of the mapping. A column that only your class has is dropped with its data.

On SQL Server, a migration that changes the collation of a key's columns fails when the key already has
Gloaming's name and columns, because EF then leaves the key in place. Drop the key before the `AlterColumn`
operations and add it again after them.

On SQLite, EF [rebuilds](../Gloaming.EntityFrameworkCore.Sqlite/README.md#when-a-migration-rebuilds-a-table)
the table where constraints differ. A table that is not `STRICT` stays so until EF rebuilds it.

### Created from the DDL text

Start with an emptied migration:

1. Check that the table is the one of this version, with the `Verify…TableAsync` method of the storage
   package, and change what it reports.
2. Add the mapping call, on SQLite also `UseSqliteStrictTables()`, and run
   `dotnet ef migrations add MapGloamingTables`.
3. In that migration, delete the operations for this table from `Up` and from `Down`. Keep the snapshot
   and the designer file.

The next Gloaming update then gives a migration with only its change. Keep the older migration that holds
the DDL text, because a new database still gets its table from it.

A later migration changes a key, check, default or index by its name, and the verification accepts other
names. If you gave one a name of your own, rename it to the one in the operations you deleted.

## What EF does not see

A change made by hand, such as a dropped check or index, stays invisible to EF: it reports no pending
change and `Migrate` succeeds. The [storage verification](../../Gloaming.StorageVerification/README.md)
reads the live table and reports the difference. Run it in a test or a deployment step also when EF
creates your tables.
