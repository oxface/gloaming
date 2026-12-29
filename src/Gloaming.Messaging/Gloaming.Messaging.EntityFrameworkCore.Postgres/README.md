# Gloaming.Messaging.EntityFrameworkCore.Postgres

An EF Core mapping of the PostgreSQL Messaging tables, for migrations only: `dotnet ef migrations add`
creates the tables that [Gloaming.Messaging.Postgres](../Gloaming.Messaging.Postgres/README.md#tables)
writes, and after a Gloaming update writes the change.

## When to use it

Your application uses the PostgreSQL Messaging stores and has EF Core migrations. Without this package you
copy the DDL text into a migration and write each later change by hand. That is supported too, and is the
way for an application without EF.

## Install

```bash
dotnet add package Gloaming.Messaging.EntityFrameworkCore.Postgres
```

It brings `Gloaming.Messaging`, `Gloaming.AdoNet.Postgres` and EF Core Relational. Your context supplies the
Npgsql provider, and the stores do not reference this package. The table of recurring generations needs
PostgreSQL 16 or later.

## Example

Call one method for each table that the module uses, with the `StorageTable` that you pass to the stores:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigurePostgresOutboxTable(new StorageTable("app", "outbox"));
}
```

## Guides

- [Gloaming's tables in your EF migrations](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md):
  [after an update](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#after-a-gloaming-update),
  [renaming a table](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-rename-or-move-a-table),
  [tables you already have](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#if-you-already-have-the-table)
  and [what EF does not see](../../Gloaming.EntityFrameworkCore/docs/mapped-tables.md#what-ef-does-not-see).
- [Gloaming.Messaging.Postgres](../Gloaming.Messaging.Postgres/README.md): the stores that write the tables, and
  [how to verify the tables](../Gloaming.Messaging.Postgres/README.md#verifying-the-tables).
- The [Exports context](../samples/Delivery/Exports/ExportDbContext.cs) of the Delivery sample creates its
  outbox this way.

## Names and limits

| Method | Table, as in `PostgresMessagingSchema` | Entity name |
| --- | --- | --- |
| `ConfigurePostgresOutboxTable(table)` | `CreateOutboxTableSql` | `Gloaming.Outbox:schema.name` |
| `ConfigurePostgresInboxTable(table)` | `CreateInboxTableSql` | `Gloaming.Inbox:schema.name` |
| `ConfigurePostgresDueIntentTable(table)` | `CreateDueIntentTableSql` | `Gloaming.DueIntent:schema.name` |
| `ConfigurePostgresContributionTables(sets, contributions)` | `CreateContributionTablesSql` | `Gloaming.ContributionSet:schema.name` and `Gloaming.Contribution:schema.name` |
| `ConfigurePostgresRecurringIntentTable(table)` | `CreateRecurringIntentTableSql` | `Gloaming.RecurringIntent:schema.name` |
| `ConfigurePostgresWorkflowTable(table)` | `CreateWorkflowTableSql` | `Gloaming.Workflow:schema.name` |

The migration creates the same columns, defaults, constraints and indexes as the DDL text, with the names
that PostgreSQL gives that text.

- **One database.** Call only the mapping methods for the database that this context uses: EF does not
  always report one for another database, and can then write SQL that yours refuses, or tables that
  differ from the DDL text.
- **Long names.** The name of a key or an index holds the table's name, cut where the whole would be
  longer than 63 bytes. The migration fails with error 42P07 if two outbox tables in one schema have names
  that share their first 29 bytes, and so do two inbox tables and two due-intent tables. Any two tables
  whose names share their first 58 bytes fail in the same way. Choose other names.
- **Your conventions.** A precision, collation or converter that your `ConfigureConventions` gives every
  property of a type doesn't change these tables. `HaveAnnotation` does, so set such an annotation per
  entity instead. A convention class or a loop of your own that sets every column does too; leave out the
  entities in the table above there.
- **No row class and no `DbSet`.** The stores write the rows with SQL on your transaction, so EF's
  change tracking, query filters and save interceptors don't see them. EF can reach the rows through
  `Set<Dictionary<string, object>>("Gloaming.Outbox:app.outbox")`, but writing them that way is not
  supported. For a read model of your own, map a class in a separate context.

## Row security

The entity takes a policy through
[`HasRlsPolicy`](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md),
which is in a package that you reference yourself. Take the entity by its name; its properties are
named like the columns, in PascalCase:

```csharp
modelBuilder.HasRlsSetting("app.tenant_id");
modelBuilder.ConfigurePostgresOutboxTable(new StorageTable("app", "outbox"));
modelBuilder.Entity("Gloaming.Outbox:app.outbox").HasRlsPolicy("TenantKey");
```

`TenantRls.ApplyAsync` deploys the policy after the migrations, as for any table. How the stores behave
under a policy is in
[Tenancy and row security](../Gloaming.Messaging.Postgres/README.md#tenancy-and-row-security).
