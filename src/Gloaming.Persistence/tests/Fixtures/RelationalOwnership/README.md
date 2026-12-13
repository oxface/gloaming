# Native relational complex ownership consumer

[RelationalDocumentsContext](RelationalDocumentsContext.cs) maps required scalar records,
nested values and optional values to ordinary columns in one tenant-owned entity's table.
It also maps a separate JSON value and root JSON collection. The tenant stays a directly
mapped entity scalar; values have no entity identity or independent table. The alternate
context configures ownership before all complex values, using the same public APIs.

[RelationalOwnershipJourney](RelationalOwnershipJourney.cs) is an executable consumer with
no test-framework dependency. Both native save paths run with automatic change detection
disabled. It checks insert/reload/replacement, nullable leaves, nested-only edits, root/nested
optional absence/presence/replacement/removal, mixed JSON and JSON-only edits, named filters,
foreign insert/attached update/delete, loaded foreign nested-only edits, tenant-key mutation,
forged detached nested-only update/delete, same-owner detached delete and rollback. Forged
current-owner claims must fail through native ownership concurrency rather than an in-memory
ownership mismatch.

The [provider tests](../../Persistence.Tests/RelationalOwnershipTests.cs) run the journey for
both registration orders on EF 10.0.13, Npgsql 10.0.3 and PostgreSQL 18.6. They independently
check model identity/table count and actual PostgreSQL column names, types, length and
nullability. The [model tests](../../PersistenceEntityFrameworkCore.Tests/RelationalMappingTests.cs) cover
nested-only detection, removed/replaced filters, disabled tokens, unsupported entity mappings
and attempted ownership inside a complex member. Existing shape/JSON tests remain separate.
The [restricted RLS tests](../../PersistencePostgres.Tests/RelationalRowSecurityTests.cs) cover nested-only
inline writes on a mixed entity with deployed policies and runtime credentials.

[ValueShapeJourney](ValueShapeJourney.cs) adds a native model/DDL control for required and
nullable record structs, root/inline primitive arrays and lists, root primitive JSON
collections, converted scalar payload leaves and optional values with a discriminator.
The native and guarded DDL must match. PostgreSQL proofs check replacement, in-place
mutations, optional presence/removal and foreign-write/concurrency refusal with automatic
detection disabled through both save paths and both registration orders.

[Graph regressions](../../PersistenceEntityFrameworkCore.Tests/MappingBoundaryTests.cs) prove that EF
accepts separate-table owned references/collections and TPH/TPT/TPC, while ownership rejects
them before or after registration, including child-only/derived-only changes. The
[independent RLS boundary tests](../../PersistencePostgres.Tests/MappingBoundaryTests.cs) deliberately
omit the base guard and require rejection before connection or tenant resolution. Native
inline-collection and nested-JSON restrictions remain EF constraints, described in the
[ownership contract](../../../Gloaming.Persistence.EntityFrameworkCore/README.md#supported-configuration-and-limits).

```sh
dotnet test --project src/Gloaming.Persistence/tests/PersistenceEntityFrameworkCore.Tests/PersistenceEntityFrameworkCore.Tests.csproj
dotnet test --project src/Gloaming.Persistence/tests/Persistence.Tests/Persistence.Tests.csproj
dotnet test --project src/Gloaming.Persistence/tests/PersistencePostgres.Tests/PersistencePostgres.Tests.csproj
```

Provider suites own disposable PostgreSQL containers/databases. `EnsureCreated` is proof setup;
applications own migrations and preservation of developer/production records. No consumer
schema or migration is changed by these fixtures. Optional complex values have required
members or discriminator markers to distinguish presence; complex collections use JSON and relationships remain
ordinary entities.
