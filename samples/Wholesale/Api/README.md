# Wholesale API

This is the single HTTP host of the [Wholesale product](../README.md). It composes native
cookie/OIDC authentication with the Access, Inventory and Sales modules through their
Contracts. For local orchestration use the [AppHost](../AppHost/README.md); the commands
below run the host on its own. [ServiceDefaults](../ServiceDefaults/README.md) adds telemetry
and the liveness check.

| Part | Gloaming capability shown |
| --- | --- |
| [ApplicationActorResolver](HttpIntegration/ApplicationActorResolver.cs) maps one issuer/subject pair to an Access user | [Actor identity for ASP.NET Core](../../../src/Gloaming.ActorIdentity/Gloaming.ActorIdentity.AspNetCore/README.md) |
| [OrganizationTenantResolver](HttpIntegration/OrganizationTenantResolver.cs) admits the selected Organization | [HTTP tenant establishment](../../../src/Gloaming.Tenancy/Gloaming.Tenancy.AspNetCore/README.md) |
| Inventory and Sales rows carry tenant ownership | [EF tenant ownership](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore/README.md) |
| Accepted profile edits stage an audit entry | [Transactional audit](../../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md) |
| Draft creation and submission accept an `operationId` | [Sales command receipts](../modules/Sales/command-receipts.md) |
| Submission reserves the customer allowance before commit | [Event reactions](../../../src/Gloaming.EventReactions/README.md) |
| [Optional Sales HTTP row security](#optional-sales-http-row-security) | [PostgreSQL row security](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md) |

## Configure and initialize

Use normal .NET configuration and secret providers; environment variables use `__` for `:`.

| Key | Meaning |
| --- | --- |
| `ConnectionStrings:Access` | Access and Inventory connection; also Sales when `ConnectionStrings:Sales` is absent. `--initialize-demo` and `--initialize-access` migrate and seed through it. |
| `ConnectionStrings:Sales` | Optional restricted Sales connection. Selects [Sales HTTP row security](#optional-sales-http-row-security). |
| `ConnectionStrings:SalesMigrations` | Sales table owner, read only by `--initialize-sales-rls`. |
| `ConnectionStrings:Setup` | Provisioning authority, read only by `--initialize-rls-demo`. |
| `RuntimePasswords:Access`, `RuntimePasswords:Sales` | Optional passwords added to the matching connection string through Npgsql. |
| `Oidc:Authority`, `Oidc:ClientId`, `Oidc:ClientSecret` | OIDC authority and authorization-code client, required for every HTTP start; the client secret is optional. |
| `DemoIdentity:Issuer`, `DemoIdentity:AlphaSubject`, `DemoIdentity:BetaSubject` | Optional finite-setup identity links. Supply all three, with an HTTPS issuer and distinct subjects. |

Point `ConnectionStrings__Access` at a fresh, disposable database and run the finite setup:

```bash
dotnet run --project samples/Wholesale/Api/Wholesale.Api.csproj -- --initialize-demo
```

This mode needs no OIDC configuration. It applies the Access, Inventory and Sales migrations,
seeds demonstration rows and exits without starting HTTP. `--initialize-access` migrates and
seeds Access only. Normal HTTP startup neither migrates nor seeds. Running setup again against
seeded rows fails. To apply migrations only, run `dotnet ef database update` on each module
project with `ConnectionStrings__Access` set; Sales also needs `--context SalesDbContext`.

The seed creates `application-alpha`, a member of `wholesale-alpha` (`north-supply`) and
`wholesale-beta` (`south-supply`), and `application-beta`, a member of Beta only. Without
`DemoIdentity` input they link to the fictional `https://identity.test` and
`https://other-identity.test` issuers. For a real login, link your provider's issuer/subject
pair to an application user; requests never create users or link accounts by email.

## Run HTTP

Configure OIDC, HTTPS and the provider's `/signin-oidc` callback, then run:

```bash
dotnet run --project samples/Wholesale/Api/Wholesale.Api.csproj -- --urls https://localhost:7443
```

Visit `/login` to sign in through OIDC and return to `/identity`. Without signing in,
`/organizations/north-supply/catalog` and `/organizations/south-supply/catalog` return 42 and 7
available `DEMO-NOTEBOOK` units. `?sku=` selects another SKU: an unknown SKU returns 404 and a
blank one returns 400. The default challenge uses cookies, so protected JSON API endpoints
return 401 instead of redirecting to the provider.

| Endpoint | Access |
| --- | --- |
| `/health`, `/health/live`, `/health/ready` | Anonymous, tenantless. `live` runs the `self` check; `ready` adds connectivity and required tables. |
| `/login` | Anonymous, tenantless; OIDC challenge returning to `/identity`. |
| `/identity`, `/public-identity` | Tenantless; the mapped application actor. `/identity` requires authentication. |
| `GET /antiforgery` | Authenticated, tenantless; issues a token bound to the application actor. |
| `/organizations/{organization}/catalog` | Public Organization access for anonymous callers and non-members. |
| `/organizations/{organization}/identity` | Authenticated active member. |
| `/organizations/{organization}/stock/{sku}` | Authenticated active member; same read as the catalog. |
| `GET/PUT .../customers/{customerId}/profile` | Authenticated active member; versioned profile edit. |

Every selected Organization requires active membership unless the endpoint adds
`.AllowPublicOrganizationAccess()` ([metadata](HttpIntegration/PublicOrganizationAccessAttribute.cs));
`.AllowAnonymous()` alone grants no Organization access. Membership is checked for each request.
The [exception handler](ContextExceptionHandler.cs) maps actor mapping failure to 403, a missing
Organization selection to 400 and an unknown or inaccessible Organization to 404.
[DemoComposition](DemoComposition.cs) shows the middleware order. [Program](Program.cs) selects
the Organization from the route; `AddOrganizationTenancyFromSubdomain` selects it from the host
name instead (see [selection utilities](../../../src/Gloaming.Tenancy/Gloaming.Tenancy.AspNetCore/README.md#optional-selection-utilities)).

All writes require an authenticated active member and an `X-CSRF-TOKEN` header from
`GET /antiforgery`. The [filter](HttpIntegration/ValidateAntiforgeryFilter.cs) validates it after
admission, and [ActorAntiforgeryData](HttpIntegration/ActorAntiforgeryData.cs) binds it to the
human actor, so acquire a new token after changing login.

## Versioned profile edit

Setup creates customer `10000000-0000-0000-0000-000000000001` in Alpha and
`10000000-0000-0000-0000-000000000002` in Beta. Any active member can edit a profile:

```javascript
const path = "/organizations/north-supply/customers/10000000-0000-0000-0000-000000000001/profile";
const { addressId, version } = await (await fetch(path)).json();
const { requestToken } = await (await fetch("/antiforgery")).json();
const response = await fetch(path, {
  method: "PUT",
  headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": requestToken },
  body: JSON.stringify({ addressId, expectedVersion: version, displayName: "New", addressLine: "New" }),
});
```

A 200 returns the committed profile. Invalid input or antiforgery returns 400, an unknown
customer/address pair 404 and a stale version 409. `displayName` allows up to 256 characters and
`addressLine` up to 512. Sales commits the customer, address and audit entry in one transaction.

## Membership administration

| Request | Behavior |
| --- | --- |
| `GET /organizations/{organization}/memberships/{membershipId}` | Status, revision and admin grant for an authorized administrator; otherwise 404. |
| `POST .../memberships/{membershipId}/suspend` | Suspends an active membership. Body: `{ "expectedRevision": 1 }`. |
| `POST .../memberships/{membershipId}/reactivate` | Reactivates a suspended membership at its current revision. |

Both POSTs return the current membership on 200. Stale revisions, invalid transitions,
self-suspension and removing the last active administrator return 409; malformed input returns
400; a missing or foreign target, or a caller without authority, returns 404. Setup grants Alpha
administration in North and Beta administration in South. Suspension
blocks the member's next request with the same cookie. Policies, transactions and audit are
described in the [Access guide](../modules/Access/README.md).

## Private draft permissions

Setup seeds a draft `a2000000-0000-0000-0000-000000000001` in each Organization. North's draft
totals 40 and is editable by `application-alpha`; South's totals 70 and is editable by
`application-beta`. Alpha's South membership grants no access to Beta's draft.

| Route under `/organizations/{organization}/draft-orders` | Behavior |
| --- | --- |
| `GET ?minimumTotal=30&limit=1` | Permitted drafts only, in counts and pages. Also `customerNameContains`, `currency`, `offset`. |
| `GET /{draftId}` | Late `IAuthorizationService` Read check, then the module's read. Missing and inaccessible both return 404. |
| `POST /` | Create a draft. Body: `operationId`, `customerId`, `currency`, `totalLimit`, `lines` (each `id`, `sku`, `quantity`, `unitPrice`). |
| `PUT /{draftId}/lines` | Batch edit: `expectedVersion`, `add` (lines), `change` (line edits), `remove` (line IDs). |
| `PUT /{draftId}/line` | Single line edit, for example `{"expectedVersion":1,"lineId":"a2000000-0000-0000-0000-000000000002","quantity":2,"unitPrice":25}`. |
| `POST /{draftId}/submit` | Submit with `expectedVersion` and an optional `operationId`. |

Sales assigns the draft `id` and code; a create body with `id`, `code` or another unknown member
returns 400. Creating a draft grants its creator Edit, and Edit governs line changes and
submission. Generate the `operationId` before sending and reuse it with the same input after an
uncertain response; see [Sales command receipts](../modules/Sales/command-receipts.md).

A draft holds at most 1,000 lines, a Sales sample rule; exceeding it returns a 400 validation
problem with an `errors.lines` entry. Stale versions return 409. Setup seeds an EUR 1000
allowance per customer. Submission reserves the allowance: exceeding it returns 409, and a
currency without an allowance returns a 409 problem titled "No order allowance exists for the
draft currency." Both roll back. Grants, queries and limits are described in the
[Sales guide](../modules/Sales/README.md).

## Optional Sales HTTP row security

Supplying `ConnectionStrings:Sales` registers Sales with
[PostgreSQL row security](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md)
over a restricted login. This composition omits draft create and submit; profile reads and
edits, draft reads and line edits remain. Access and Inventory keep using
`ConnectionStrings:Access`, which must also be a restricted login in this mode.

| Sales table | Runtime privileges |
| --- | --- |
| `customer_profiles`, `customer_addresses`, `draft_orders`, `draft_order_lines` | SELECT, INSERT, UPDATE, DELETE |
| `draft_order_grants`, `command_receipts` | SELECT |
| `audit_entries` | SELECT, INSERT |
| Other Sales tables | None |

The [AppHost RLS graph](../AppHost/README.md#optional-sales-rls-graph) provisions this mode
with `--initialize-rls-demo`. To set it up by hand on a fresh database, use a table-owner login
and two runtime logins that have no role memberships, no CREATE on schema `sales`, and no
superuser, BYPASSRLS, CREATEROLE or CREATEDB:

1. Run `--initialize-demo` with `ConnectionStrings:Access` set to the owner connection.
2. As the owner, grant the Access login the privileges in [RlsDemoSetup](RlsDemoSetup.cs),
   replacing `wholesale_access` with your Access login.
3. Set `ConnectionStrings:Access`, `ConnectionStrings:Sales` and `ConnectionStrings:SalesMigrations`
   to the Access, Sales and owner logins, then run the API with `--initialize-sales-rls`.
4. Remove `SalesMigrations` from the configuration and start HTTP normally.

[SalesHttpRowSecurity](SalesHttpRowSecurity.cs) applies the Sales policies and grants. At
startup it runs the library's
[deployment verifier](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)
and checks both logins' privileges; a failed check stops startup. In this mode startup also
refuses nonempty `Setup`, `SalesMigrations` or `Parameters:postgres-password` values. Row
security enforces tenant equality only; Sales grants still decide which drafts a member sees.

## Proofs

[Integration tests](../IntegrationTests/Api) run this host with TestServer on PostgreSQL
Testcontainers, without an OIDC provider. The [runtime](../SystemTests/RuntimeTests.cs) tests run
it under the AppHost with inert OIDC settings; the [browser](../SystemTests/BrowserTests.cs)
tests add the local Keycloak. See [development commands](../../../docs/development.md).
