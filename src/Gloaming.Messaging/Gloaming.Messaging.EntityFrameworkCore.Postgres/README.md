# PostgreSQL Messaging tables in EF migrations

An EF Core mapping of the tables that
[Gloaming.Messaging.Postgres](../Gloaming.Messaging.Postgres/README.md#tables) writes, for
migrations only. With it, `dotnet ef migrations add` creates the tables, and after a Gloaming update
writes the change. Without it, you copy the DDL text into a migration and write each change by hand;
that stays supported, and is the way for an application without EF.

```bash
dotnet add package Gloaming.Messaging.EntityFrameworkCore.Postgres
```

The package references `Gloaming.Messaging` and EF Core Relational. Your context supplies the Npgsql
provider, and no storage package references this one.

Up to 0.3.0 this package ID held the PostgreSQL storage itself. The storage is now in
`Gloaming.Messaging.Postgres`.

## Map the tables

Call one method for each table that the module uses:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigurePostgresOutboxTable(new StorageTable("app", "outbox"));
}
```

| Method | Table, as in `PostgresMessagingSchema` | Entity name |
| --- | --- | --- |
| `ConfigurePostgresOutboxTable(table)` | `CreateOutboxTableSql` | `Gloaming.Outbox:schema.name` |
| `ConfigurePostgresInboxTable(table)` | `CreateInboxTableSql` | `Gloaming.Inbox:schema.name` |
| `ConfigurePostgresDueIntentTable(table)` | `CreateDueIntentTableSql` | `Gloaming.DueIntent:schema.name` |
| `ConfigurePostgresContributionTables(sets, contributions)` | `CreateContributionTablesSql` | `Gloaming.ContributionSet:schema.name` and `Gloaming.Contribution:schema.name` |
| `ConfigurePostgresRecurringIntentTable(table)` | `CreateRecurringIntentTableSql` | `Gloaming.RecurringIntent:schema.name` |
| `ConfigurePostgresWorkflowTable(table)` | `CreateWorkflowTableSql` | `Gloaming.Workflow:schema.name` |

Call only the mapping methods for the database that this context uses: EF does not always report one
for another database, and can then write SQL that yours refuses, or tables that differ from the DDL
text.

Pass the `StorageTable` that you pass to the stores. The
[Exports sample](../samples/Delivery/Exports/ExportDbContext.cs) creates its outbox this way.

The migration creates the same columns, defaults, constraints and indexes as the DDL text, under the
same names. Only the order of the columns differs, because EF sorts them by name; Gloaming's SQL
names every column. A
[test](../tests/MessagingEntityFrameworkCorePostgres.Tests/MappedTableTests.cs) compares the two in
PostgreSQL's catalog.

A precision, collation or converter that your `ConfigureConventions` gives every property of a type
doesn't change these tables. `HaveAnnotation` does, so set such an annotation per entity instead. A
convention class or a loop of your own that sets every column does too; leave out the entities in the
table above there.

If two tables of one kind in one schema have long names with the same start, their shortened index
names are equal and the migration fails with `42P07`; choose names that differ early.

The mapping has no row class and no `DbSet`. Gloaming keeps writing the rows with SQL on your
transaction, so EF's change tracking, query filters and save interceptors don't see them. EF can
reach the rows through `Set<Dictionary<string, object>>("Gloaming.Outbox:app.outbox")`, but writing
them that way is not supported. For a read model of your own, map a class in a separate context.

## After a Gloaming update

Run `dotnet ef migrations add`, read the migration and apply it. Before you add it, EF's `Migrate`
throws for the pending model change.

A column that a later version renames keeps its property name in the mapping, so EF renames the
column and keeps its data.

If you rename a table yourself, by passing another name, EF drops the old table and creates a new
one, because the entity is named after its table. Replace the generated operations with
`migrationBuilder.RenameTable(...)`, and rename its key and indexes as the generated ones are named.
Another schema is a move that EF writes correctly.

## If you already have the tables

EF compares the model with its own snapshot, not with the database. An application whose tables came
from the DDL text starts with an emptied migration (for tables that 0.3.0's mapping created, see the
[upgrade steps](../../../docs/compatibility.md#keep-the-messaging-tables-in-ef-migrations)):

1. Check that each table is the one of this version, with
   [`Verify…TableAsync`](../Gloaming.Messaging.Postgres/README.md#verifying-the-tables), and change
   what it reports.
2. Add the `ConfigurePostgres…` calls and run `dotnet ef migrations add MapMessagingTables`.
3. In that migration, delete the operations for these tables from `Up` and from `Down`. Keep the
   snapshot and the designer file.

The next Gloaming update then gives a migration with only its change. Keep the older migration that
holds the DDL text, because a new database still gets its tables from it. If you gave keys or
indexes names of your own, rename them to those in the operations you deleted, because a later
migration changes them by name.

## What EF does not see

A change made by hand, such as a dropped index, stays invisible to EF: it reports no pending change
and `Migrate` succeeds. The verification reads the live table and reports the difference. Run it in
a test or a deployment step also when EF creates your tables.

## Row security

The entity takes a policy through
[`WithRlsPolicy`](../../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md),
which is in a package that you reference yourself. Take the entity by its name; its properties are
named like the columns, in PascalCase:

```csharp
modelBuilder.HasRlsSetting("app.tenant_id");
modelBuilder.ConfigurePostgresOutboxTable(new StorageTable("app", "outbox"));
modelBuilder.Entity("Gloaming.Outbox:app.outbox").WithRlsPolicy("TenantKey");
```

`TenantRowSecurityInventory.ApplyAsync` deploys the policy after the migrations, as for any table. A
[test](../../../tests/ContextComposition.Tests/MappedOutboxPolicyTests.cs) runs this on PostgreSQL.
How the stores behave under a policy is in
[Tenancy and row security](../Gloaming.Messaging.Postgres/README.md#tenancy-and-row-security).
