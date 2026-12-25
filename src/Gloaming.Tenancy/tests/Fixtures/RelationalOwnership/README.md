# Native relational complex ownership consumer

[RelationalDocumentsContext](RelationalDocumentsContext.cs) maps required scalar records,
nested values and optional values to ordinary columns in one tenant-owned entity's table.
It also maps a separate JSON value and root JSON collection. The tenant stays a directly
mapped entity scalar; values have no entity identity or independent table. The alternate
context configures ownership before all complex values, using the same public APIs.

[ValueShapesContext](ValueShapesContext.cs) maps required and nullable record structs,
root/inline primitive arrays and lists, a root primitive JSON collection, a converted scalar
payload leaf and an optional value with a discriminator. Its native variant maps the same
values with a plain query filter instead of ownership. It maps one root array to jsonb on
PostgreSQL; the other providers store primitive collections as JSON text.

The [provider tests](../../Behaviour/RelationalOwnershipBehaviour.cs) run both contexts for both
registration orders and both native save paths on EF 11.0.1 with PostgreSQL 18.6, SQL Server
2022 and SQLite. Automatic change detection is off, and each save first calls
`DetectChanges()`. They check insert/reload/replacement, nullable leaves, nested-only edits,
optional absence/presence/replacement/removal, mixed JSON and JSON-only edits, named filters,
foreign insert/attached update/delete, loaded foreign nested-only edits, tenant-key mutation,
forged detached nested-only update/delete, same-owner detached delete and rollback. Forged
current-owner claims must fail through native ownership concurrency rather than an in-memory
ownership mismatch. They also check the stored column names, and that the native and guarded
value-shape DDL match; the PostgreSQL suite also checks the column types, length and
nullability. The [model tests](../../Behaviour/RelationalMappingBehaviour.cs) cover
nested-only detection, removed/replaced filters, disabled tokens, unsupported entity mappings
and attempted ownership inside a complex member. Shape and JSON tests are separate.
The [restricted RLS tests](../../TenancyPostgres.Tests/RelationalRowSecurityTests.cs) cover nested-only
inline writes on a mixed entity with deployed policies and runtime credentials.

[Graph regressions](../../Behaviour/MappingBoundaryBehaviour.cs) prove that EF
accepts separate-table owned references/collections and TPH/TPT/TPC, while ownership rejects
them before or after registration, including child-only/derived-only changes. The
[independent RLS boundary tests](../../TenancyPostgres.Tests/MappingBoundaryTests.cs) deliberately
omit the base guard and require rejection before connection or tenant resolution. Native
inline-collection and nested-JSON restrictions remain EF constraints, described in the
[ownership contract](../../../Gloaming.Tenancy.EntityFrameworkCore/README.md#supported-configuration-and-limits).

```sh
dotnet test --project src/Gloaming.Tenancy/tests/TenancyEntityFrameworkCore.Tests/TenancyEntityFrameworkCore.Tests.csproj
dotnet test --project src/Gloaming.Tenancy/tests/TenancyOwnershipPostgres.Tests/TenancyOwnershipPostgres.Tests.csproj
dotnet test --project src/Gloaming.Tenancy/tests/TenancySqlite.Tests/TenancySqlite.Tests.csproj
dotnet test --project src/Gloaming.Tenancy/tests/TenancySqlServer.IntegrationTests/TenancySqlServer.IntegrationTests.csproj
dotnet test --project src/Gloaming.Tenancy/tests/TenancyPostgres.Tests/TenancyPostgres.Tests.csproj
```

Provider suites own disposable PostgreSQL and SQL Server containers/databases or SQLite files. `EnsureCreated` is proof setup;
applications own migrations and preservation of developer/production records. No consumer
schema or migration is changed by these fixtures. Optional complex values have required
members or discriminator markers to distinguish presence; complex collections use JSON and relationships remain
ordinary entities.
