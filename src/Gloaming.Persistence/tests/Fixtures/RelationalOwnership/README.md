# Native relational complex ownership consumer

[RelationalDocumentsContext](RelationalDocumentsContext.cs) maps required scalar records,
nested values and optional values to ordinary columns in one tenant-owned entity's table.
It also maps a separate JSON value and root JSON collection. The tenant stays a directly
mapped entity scalar; values have no entity identity or independent table. The alternate
context configures ownership before all complex values, using the same public APIs.

[RelationalOwnershipJourney](RelationalOwnershipJourney.cs) is an executable consumer with
no test-framework dependency. Both native save paths run with automatic change detection
disabled, and the consumer calls `DetectChanges()` before each save. It checks
insert/reload/replacement, nullable leaves, nested-only edits, root/nested
optional absence/presence/replacement/removal, mixed JSON and JSON-only edits, named filters,
foreign insert/attached update/delete, loaded foreign nested-only edits, tenant-key mutation,
forged detached nested-only update/delete, same-owner detached delete and rollback. Forged
current-owner claims must fail through native ownership concurrency rather than an in-memory
ownership mismatch.

The [provider tests](../../TestSupport/RelationalOwnershipTests.cs) run the journey for
both registration orders on EF 11.0.1 with PostgreSQL 18.6, SQL Server 2022 and SQLite. They
independently check model identity/table count and the stored column names; the PostgreSQL suite
also checks the column types, length and nullability. The [model tests](../../TestSupport/RelationalMappingTests.cs) cover
nested-only detection, removed/replaced filters, disabled tokens, unsupported entity mappings
and attempted ownership inside a complex member. Shape and JSON tests are separate.
The [restricted RLS tests](../../PersistencePostgres.Tests/RelationalRowSecurityTests.cs) cover nested-only
inline writes on a mixed entity with deployed policies and runtime credentials.

[ValueShapeJourney](ValueShapeJourney.cs) adds a native model/DDL control for required and
nullable record structs, root/inline primitive arrays and lists, root primitive JSON
collections, converted scalar payload leaves and optional values with a discriminator.
The native and guarded DDL must match. The consumer maps one root array to jsonb on PostgreSQL;
the other providers store primitive collections as JSON text. Provider proofs check replacement, in-place
mutations, optional presence/removal and foreign-write/concurrency refusal with automatic
detection disabled, detected before each save, through both save paths and both registration
orders.

[Graph regressions](../../TestSupport/MappingBoundaryTests.cs) prove that EF
accepts separate-table owned references/collections and TPH/TPT/TPC, while ownership rejects
them before or after registration, including child-only/derived-only changes. The
[independent RLS boundary tests](../../PersistencePostgres.Tests/MappingBoundaryTests.cs) deliberately
omit the base guard and require rejection before connection or tenant resolution. Native
inline-collection and nested-JSON restrictions remain EF constraints, described in the
[ownership contract](../../../Gloaming.Persistence.EntityFrameworkCore/README.md#supported-configuration-and-limits).

```sh
dotnet test --project src/Gloaming.Persistence/tests/PersistenceEntityFrameworkCore.Tests/PersistenceEntityFrameworkCore.Tests.csproj
dotnet test --project src/Gloaming.Persistence/tests/Persistence.Tests/Persistence.Tests.csproj
dotnet test --project src/Gloaming.Persistence/tests/PersistenceSqlite.Tests/PersistenceSqlite.Tests.csproj
dotnet test --project src/Gloaming.Persistence/tests/PersistenceSqlServer.IntegrationTests/PersistenceSqlServer.IntegrationTests.csproj
dotnet test --project src/Gloaming.Persistence/tests/PersistencePostgres.Tests/PersistencePostgres.Tests.csproj
```

Provider suites own disposable PostgreSQL and SQL Server containers/databases or SQLite files. `EnsureCreated` is proof setup;
applications own migrations and preservation of developer/production records. No consumer
schema or migration is changed by these fixtures. Optional complex values have required
members or discriminator markers to distinguish presence; complex collections use JSON and relationships remain
ordinary entities.
