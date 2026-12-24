# Wholesale reference application

Wholesale is the reference application for Gloaming. It is a composition suite and a worked
sample: it proves that the library families work together in one application and shows how. It is
not a template; for the structure of your own application, follow the
[modular monolith patterns](../../modular-monolith-patterns/README.md). Its three [modules](modules/README.md),
Access, Sales and Inventory, each have a Contracts project and their own PostgreSQL schema and
migrations.

| Project | Role |
| --- | --- |
| [Api](Api/README.md) | HTTP host: OIDC login, Organization admission, public catalog, customer profiles, membership administration and private draft orders. Also runs finite demo setup. |
| [Worker](Worker/README.md) | Worker and operations executable: the reservation workflow over a broker (default) or a local transport, Inventory operator commands and stock regeneration. |
| [AppHost](AppHost/README.md) | Aspire local runtime: PostgreSQL, the API, demo setup and a local Logto. |
| [E2E.AppHost](AppHost/README.md#isolated-run) | The same graph without the data volume, for the system tests. |
| [Orchestration](Orchestration/WholesaleResourceExtensions.cs) | The resources that both AppHosts add. |
| [ServiceDefaults](ServiceDefaults/README.md) | Native telemetry and liveness wiring shared by the API and Worker. |
| [Tests](IntegrationTests/README.md#start-reading-here) | In-process tests on one PostgreSQL container. The three journey tests are the place to start reading. |
| [IntegrationTests](IntegrationTests/README.md) | Tests that start processes or use RabbitMQ, and the guide to both test projects. |
| [TestSupport](TestSupport/Wholesale.TestSupport.csproj) | Helpers that both test projects use. |
| SystemTests | Aspire, Logto and Chromium runtime and browser tests. |

## Vocabulary

These terms are Wholesale's own policy; the repository [glossary](../../CONTEXT.md) holds the
library terms.

**Access model**:
The product's model of application users, external identities, Organizations and memberships.
_Avoid_: Execution context, authentication provider

**Application user**:
A person represented by a stable product identity, independently of their login provider
or tenant memberships.
_Avoid_: External identity, actor

**External identity**:
A login account at an authentication provider, associated with an application user.
_Avoid_: Application user, email address

**Organization**:
The sample's business grouping of users, memberships and resources, corresponding to a
technical tenant boundary in this sample.
_Avoid_: Universal tenant model, authentication-provider tenant

**Membership**:
An application user's relationship to an Organization; one user can belong to multiple
Organizations.
_Avoid_: Actor identity, tenant selection, permission

## Run

Start with the [AppHost](AppHost/README.md), or run the API on its own against a disposable
PostgreSQL database:

```bash
dotnet run --project samples/Wholesale/Api/Wholesale.Api.csproj -- --initialize-demo
```

`--initialize-demo` applies the Access, Sales and Inventory migrations and seeds users,
Organizations, catalog stock, customers, a private draft per Organization and an EUR 1000
allowance per customer, then creates the API's three restricted logins. A later run adds only what
is missing. The API's HTTP startup never migrates or seeds. The [API guide](Api/README.md) lists the configuration
and the seeded data.

The API runs only on [those logins](Api/README.md#restricted-logins-and-sales-row-security), and
every Sales profile and draft operation runs under PostgreSQL row security. The Worker runs on
its own logins, which its finite `--role setup` creates; see the [Worker guide](Worker/README.md).
Every Wholesale login is created and verified by the
[same helper](modules/Sales/Sales/RowSecurity/RuntimeLogin.cs), and every Wholesale runtime path
refuses a superuser or table-owner login.

## Packaging and proofs

Wholesale projects are not packable: only libraries under `src/` opt in through
[`src/Directory.Build.props`](../../src/Directory.Build.props), and the
[local pack command](../../docs/development.md#package-candidates-and-smoke) delivers them. Independent technical examples
live beside their Gloaming families under `src/` and do not depend on Wholesale. See the
[test map](../../tests/README.md) for proof ownership.
