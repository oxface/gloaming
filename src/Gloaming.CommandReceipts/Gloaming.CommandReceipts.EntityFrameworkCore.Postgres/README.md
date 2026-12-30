# Gloaming.CommandReceipts.EntityFrameworkCore.Postgres

An EF Core mapping of the PostgreSQL command receipts table, for migrations only:
`dotnet ef migrations add` creates the table that
[Gloaming.CommandReceipts.Postgres](../Gloaming.CommandReceipts.Postgres/README.md#the-table) writes, and
after a Gloaming update writes the change.

## When to use it

Your application uses the PostgreSQL receipt store and has EF Core migrations. Without this package you
copy the DDL text into a migration and write each later change by hand. That is supported too, and is the
way for an application without EF.

## Install

```bash
dotnet add package Gloaming.CommandReceipts.EntityFrameworkCore.Postgres
```

It brings EF Core Relational and [`Gloaming.AdoNet.Postgres`](../../Gloaming.AdoNet/README.md), and no other
Gloaming package. Your context supplies the Npgsql provider, and the receipt store does not reference this
package.

## Example

Call the method once for each receipts table, with the schema and the name that you pass to the store:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ConfigurePostgresCommandReceiptTable("app", "command_receipts");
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

The migration creates the same columns and constraints as the DDL text, with the same names: that of
the check is in the text, and PostgreSQL gives the key its name.

- **One database.** Call only the mapping method for the database that this context uses: EF does not
  report one for another database, and can then write SQL that yours refuses, or a table that differs
  from the DDL text.
- **Long names.** The key's name holds the table's name, cut where the whole would be longer than 63
  bytes. If two tables in one schema have names that share their first 58 bytes, their keys get equal
  names and the migration fails with error 42P07; choose other names.
- **Your conventions.** A precision, collation or converter that your `ConfigureConventions` gives every
  property of a type doesn't change this table. `HaveAnnotation` does, so set such an annotation per
  entity instead. A convention class or a loop of your own that sets every column does too; leave out
  this entity there.
- **No row class and no `DbSet`.** The store writes the rows with SQL on your transaction, so EF's
  change tracking, query filters and save interceptors don't see them. EF can reach the rows through
  `Set<Dictionary<string, object>>("Gloaming.CommandReceipt:app.command_receipts")`, but writing them
  that way is not supported. For a read model of your own, map a class in a separate context.
- **The lock.** The schema and the name are part of the store's
  [lock](../Gloaming.CommandReceipts.Postgres/README.md#v1-lock-frame), so stop the old writers before you
  change either.

## Row security

The entity takes a policy through
[`HasRlsPolicy`](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md),
which is in a package that you reference yourself. Take the entity by its name; its properties are
named like the columns, in PascalCase:

```csharp
modelBuilder.HasRlsSetting("app.tenant_id");
modelBuilder.ConfigurePostgresCommandReceiptTable("app");
modelBuilder.Entity("Gloaming.CommandReceipt:app.command_receipts").HasRlsPolicy("ScopeKey");
```

The policy compares the setting with the whole scope key, so it fits a store whose scope key is the
tenant's key. `TenantRls.ApplyAsync` deploys the policy after the migrations, as for any table.
