# Tenancy family

Explicit operation tenant selection, with optional native HTTP admission, EF Core ownership filtering,
protected-write validation and PostgreSQL RLS.

This directory groups source, documentation and library tests. Each package retains its own
public contract and dependencies; the family is not an umbrella runtime package.

| Package | Responsibility and dependencies |
| --- | --- |
| [Gloaming.Tenancy](Gloaming.Tenancy/README.md) | Package-free selected-tenant/tenantless values, single-assignment operation accessor with its DI registration, and explicit tenant requirement. |
| [Gloaming.Tenancy.AspNetCore](Gloaming.Tenancy.AspNetCore/README.md) | References only the core and native ASP.NET Core; optional route/subdomain candidate utilities and post-authorization establishment. |
| [Gloaming.Tenancy.EntityFrameworkCore](Gloaming.Tenancy.EntityFrameworkCore/README.md) | References `Gloaming.EntityFrameworkCore` (the save coordinator) and EF Core Relational; consumer-selected ownership property, named equality filter and native concurrency predicate. |
| [Gloaming.Tenancy.EntityFrameworkCore.Postgres](Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md) | Optional read/write policies for ownership-declared and policy-only tables, automatic tenant context (transaction-local by default), policy deployment from the model with a deployed-policy verifier, and tenantless lanes; references ownership, the core, StorageVerification and Npgsql. |

Each package README states its setup, errors, consumer obligations and what it does not support.
The [Wholesale Api](../../samples/Wholesale/Api/README.md) and
[PersistenceDemo](samples/PersistenceDemo/README.md) demonstrate adoption.

For PostgreSQL row security keyed by the operation tenant, select the separate optional
[PostgreSQL adapter](Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md).

See the [native operation recipe](docs/composition.md) and the
[test that runs it](../../tests/ContextComposition.Tests/CompositionTests.cs).

Library tests:

- [Tenancy.Tests](tests/Tenancy.Tests/Tenancy.Tests.csproj)
- [TenancyAspNetCore.Tests](tests/TenancyAspNetCore.Tests/TenancyAspNetCore.Tests.csproj)
- [TenancyEntityFrameworkCore.Tests](tests/TenancyEntityFrameworkCore.Tests/TenancyEntityFrameworkCore.Tests.csproj):
  model and write-guard proofs with the model conventions of Npgsql and of SQL Server's EF provider,
  opening no database.
- [TenancyOwnershipPostgres.Tests](tests/TenancyOwnershipPostgres.Tests/TenancyOwnershipPostgres.Tests.csproj): GUID, JSON and relational
  ownership adopters on PostgreSQL.
- [TenancySqlite.Tests](tests/TenancySqlite.Tests/TenancySqlite.Tests.csproj) and
  [TenancySqlServer.IntegrationTests](tests/TenancySqlServer.IntegrationTests/TenancySqlServer.IntegrationTests.csproj):
  the same adopter proofs, shared through
  [Tenancy.Behaviour](tests/Behaviour/Tenancy.Behaviour.csproj), on SQLite and SQL Server, and on
  SQLite the model and write-guard proofs too.
- [TenancyPostgres.Tests](tests/TenancyPostgres.Tests/TenancyPostgres.Tests.csproj): independent fluent RLS consumer and actual read/write enforcement.
- [TenancyPostgres.IntegrationTests](tests/TenancyPostgres.IntegrationTests/TenancyPostgres.IntegrationTests.csproj):
  the [PersistenceDemo](samples/PersistenceDemo/README.md) program, run as its own process.

Run a selected project from the repository root using `dotnet test --project <path>`.
The [test guide](../../tests/README.md) lists suite ownership, selection and infrastructure needs;
[development commands](../../docs/development.md) cover native/container setup.
