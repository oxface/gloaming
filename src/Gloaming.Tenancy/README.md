# Tenancy family

Explicit operation tenant selection, with optional native HTTP admission and PostgreSQL
transaction-context utilities.

This directory groups source, documentation and library tests. Each package retains its own
public contract and dependencies; the family is not an umbrella runtime package.

| Package | Responsibility and dependencies |
| --- | --- |
| [Gloaming.Tenancy](Gloaming.Tenancy/README.md) | Package-free selected-tenant/tenantless values, single-assignment operation accessor and explicit tenant requirement. |
| [Gloaming.Tenancy.AspNetCore](Gloaming.Tenancy.AspNetCore/README.md) | References only the core and native ASP.NET Core; optional route/subdomain candidate utilities and post-authorization establishment. |
| [Gloaming.Tenancy.EntityFrameworkCore.Postgres](Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md) | References the core, EF Relational and Npgsql; explicit transaction-local database context from the selected tenant. Policies, privileges and transactions stay consumer-owned. |

[Current capabilities, consumer obligations and deferred context](docs/capabilities.md)
explain composition. Follow the selected package's README for explicit setup and errors.
The [executable consumer](../../samples/Wholesale/Api/README.md) demonstrates adoption.

For ownership-declared automatic PostgreSQL setup, select the separate optional
[Persistence/PostgreSQL adapter](../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md);
it [compares itself with the explicit transaction-local utility above](../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#explicit-utility-or-this-interceptor).

See the [native operation recipe](docs/composition.md) and its
[cross-family composition proofs](../../tests/ContextComposition.Tests/CompositionTests.cs).

Library tests:

- [Tenancy.Tests](tests/Tenancy.Tests/Tenancy.Tests.csproj)
- [TenancyAspNetCore.Tests](tests/TenancyAspNetCore.Tests/TenancyAspNetCore.Tests.csproj)
- [TenancyPostgres.Tests](tests/TenancyPostgres.Tests/TenancyPostgres.Tests.csproj)

Run a selected project from the repository root using `dotnet test --project <path>`.
The [test guide](../../tests/README.md) lists suite ownership, selection and infrastructure needs;
[development commands](../../docs/development.md) cover native/container setup.
