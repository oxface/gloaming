# Tenant ownership example

A console program with two modules, Inventory and Sales, in one PostgreSQL database. Each module has a
`DbContext`, a schema and a migration history of its own. It uses
[`Gloaming.Tenancy`](../../Gloaming.Tenancy/README.md) for the tenant of a scope and
[`Gloaming.Tenancy.EntityFrameworkCore`](../../Gloaming.Tenancy.EntityFrameworkCore/README.md) for the filter and the
save guard.

Run it from the repository root against a database that you can throw away:

```bash
export PERSISTENCE_DEMO_CONNECTION_STRING='<disposable PostgreSQL connection string>'
dotnet run --project src/Gloaming.Tenancy/samples/PersistenceDemo/PersistenceDemo.csproj
```

[Program](Program.cs) migrates both modules. In one scope for each of the tenants `demo-alpha` and `demo-beta` it then
creates or reads one stock row and one customer, each module in a transaction of its own, and prints them. Running it
again keeps the rows. At the end it shows, in a scope of `demo-alpha`, that the stock row of `demo-beta` isn't visible
and that a save refuses a new row for `demo-beta`:

```text
demo-alpha: WIDGET availability=42
demo-alpha: BUYER customer=Alpha Retail
demo-beta: WIDGET availability=7
demo-beta: BUYER customer=Beta Retail
demo-alpha: sees demo-beta stock=False
demo-alpha: refused a demo-beta row: ForeignOwner
```

- [DemoComposition](DemoComposition.cs) registers the two contexts, each with its save guard.
- [InventoryDbContext](Inventory/InventoryDbContext.cs) has a tenant-owned table with a soft-deletion filter beside the
  tenant's, and a table that belongs to no tenant.
- [SalesDbContext](Sales/SalesDbContext.cs) has a relationship that can't cross tenants, because the tenant is part of
  the foreign key, and a version column as concurrency token.

The program uses no [PostgreSQL row security](../../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md), so only the
filter and the guard separate the tenants here. SQL that goes around them reaches every tenant's rows.
