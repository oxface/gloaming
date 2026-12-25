# Tenant ownership example

Two native DbContexts own separate schemas and migration histories in one PostgreSQL database.
Each uses the optional ownership mapping and registers its save guard explicitly, with a scoped
Tenancy accessor. The application supplies owner values, migrations, transaction boundaries,
SaveChanges and commits. It references neither ActorIdentity nor the Wholesale application.

```bash
export PERSISTENCE_DEMO_CONNECTION_STRING='<disposable PostgreSQL connection string>'
dotnet run --project src/Gloaming.Tenancy/samples/PersistenceDemo/PersistenceDemo.csproj
```

[Program](Program.cs) explicitly migrates Inventory and Sales, then creates or reads one row
per module for each of `demo-alpha` and `demo-beta`. Repeated execution against the same
disposable database retains those rows. Each run ends by showing that `demo-alpha` does not see
`demo-beta`'s stock row and that ownership validation refuses to save a row for `demo-beta` in
`demo-alpha`'s scope. No transaction spans the two contexts; the same native
cached model reads the current scope's tenant through the mapped accessor. Quantities and names
are demonstration data, not a stock or customer management feature.

[InventoryDbContext](Inventory/InventoryDbContext.cs) shows an owned row, an independent
soft-deletion filter and a global table. [SalesDbContext](Sales/SalesDbContext.cs) also contains
a same-tenant relationship and native optimistic version field. Each context owns its single
migration. The [model/write-guard suite](../../tests/TenancyEntityFrameworkCore.Tests/SampleModuleSchemaTests.cs)
checks that each context's mapping and migration stay in its own schema.

The library suites ([model/write guards](../../tests/TenancyEntityFrameworkCore.Tests/TenancyEntityFrameworkCore.Tests.csproj),
[GUID/complex-value adopters](../../tests/TenancyOwnershipPostgres.Tests/TenancyOwnershipPostgres.Tests.csproj)) own stored-owner
forgery, missing owners, detached updates/deletes and global data. Wholesale owns the consumer
relationship, migration and transaction journeys. See the [ownership contract](../../Gloaming.Tenancy.EntityFrameworkCore/README.md)
for stored-owner concurrency, native SQL/bulk bypasses and supported mappings. RLS remains a
[separately selected adapter](../../Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
with consumer-provisioned policies, grants and transaction discipline.
