# Persistence family

Optional native EF Core ownership filtering, protected-write validation and PostgreSQL RLS.

This directory groups source, documentation and library tests. Each package retains its own
public contract and dependencies; the family is not an umbrella runtime package.

| Package | Responsibility and dependencies |
| --- | --- |
| [Gloaming.Persistence.EntityFrameworkCore](Gloaming.Persistence.EntityFrameworkCore/README.md) | References `Gloaming.EntityFrameworkCore` (the save coordinator) and EF Core Relational; consumer-selected ownership property, named equality filter and native concurrency predicate. |
| [Gloaming.Persistence.EntityFrameworkCore.Postgres](Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md) | Optional read/write policies for ownership-declared and policy-only tables, automatic tenant context (transaction-local by default), policy deployment from the model with a deployed-policy verifier, and tenantless lanes; references ownership, Tenancy core, StorageVerification and Npgsql. |

Each package README states its setup, errors, consumer obligations and what it does not support.
The [executable consumer](samples/PersistenceDemo/README.md) demonstrates adoption.

Library tests:

- [PersistenceEntityFrameworkCore.Tests](tests/PersistenceEntityFrameworkCore.Tests/PersistenceEntityFrameworkCore.Tests.csproj):
  model and write-guard proofs with Npgsql's model conventions, opening no database.
- [Persistence.Tests](tests/Persistence.Tests/Persistence.Tests.csproj): GUID, JSON and relational
  ownership adopters on PostgreSQL.
- [PersistenceSqlite.Tests](tests/PersistenceSqlite.Tests/PersistenceSqlite.Tests.csproj) and
  [PersistenceSqlServer.IntegrationTests](tests/PersistenceSqlServer.IntegrationTests/PersistenceSqlServer.IntegrationTests.csproj):
  the same model and adopter proofs, shared through
  [Persistence.TestSupport](tests/TestSupport/Persistence.TestSupport.csproj), on SQLite and SQL Server.
- [PersistencePostgres.Tests](tests/PersistencePostgres.Tests/PersistencePostgres.Tests.csproj): independent fluent RLS consumer and actual read/write enforcement.
- [PersistencePostgres.IntegrationTests](tests/PersistencePostgres.IntegrationTests/PersistencePostgres.IntegrationTests.csproj):
  the [PersistenceDemo](samples/PersistenceDemo/README.md) program, run as its own process.

Run a selected project from the repository root using `dotnet test --project <path>`.
The [test guide](../../tests/README.md) lists suite ownership, selection and infrastructure needs;
[development commands](../../docs/development.md) cover native/container setup.
