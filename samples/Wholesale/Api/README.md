# Wholesale API

This is the single HTTP host of the [Wholesale product](../README.md). It composes native
cookie/OIDC authentication with the Access, Inventory and Sales modules through their
Contracts, and runs only on [three restricted logins](#restricted-logins-and-sales-row-security).
For local orchestration use the [AppHost](../AppHost/README.md); the commands below run the host
on its own. [ServiceDefaults](../ServiceDefaults/README.md) adds telemetry and the liveness check.

| Part | Gloaming capability shown |
| --- | --- |
| [ApplicationActorResolver](HttpIntegration/ApplicationActorResolver.cs) maps one issuer/subject pair to an Access user | [Actor identity for ASP.NET Core](../../../src/Gloaming.ActorIdentity/Gloaming.ActorIdentity.AspNetCore/README.md) |
| [OrganizationTenantResolver](HttpIntegration/OrganizationTenantResolver.cs) admits the selected Organization | [HTTP tenant establishment](../../../src/Gloaming.Tenancy/Gloaming.Tenancy.AspNetCore/README.md) |
| Inventory and Sales rows carry tenant ownership | [EF tenant ownership](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore/README.md) |
| Accepted profile edits stage an audit entry | [Transactional audit](../../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md) |
| Draft creation and submission accept an `operationId` | [Sales command receipts](../modules/Sales/command-receipts.md) |
| Submission reserves the customer allowance before commit | [Event reactions](../../../src/Gloaming.EventReactions/README.md) |
| [Sales row security](#restricted-logins-and-sales-row-security) on the Sales login | [PostgreSQL row security](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md) |

## Configure and initialize

Use normal .NET configuration and secret providers; environment variables use `__` for `:`.

| Key | Meaning |
| --- | --- |
| `ConnectionStrings:Access` | Restricted Access login. |
| `ConnectionStrings:Sales` | Restricted Sales login, under the Sales HTTP row security policies. |
| `ConnectionStrings:Inventory` | Restricted Inventory login; it only reads the stock catalog. |
| `ConnectionStrings:Setup` | A login with CREATEROLE that owns the module schemas (the AppHost uses the PostgreSQL administrator), read only by `--initialize-demo`. The HTTP host refuses to start with it. |
| `RuntimePasswords:Access`, `RuntimePasswords:Sales`, `RuntimePasswords:Inventory` | Optional passwords added to the matching connection string through Npgsql. |
| `Oidc:Authority`, `Oidc:ClientId`, `Oidc:ClientSecret` | OIDC authority and authorization-code client, required for every HTTP start; the client secret is optional. |
| `Authentication:Schemes:oidc:Scope:0`, `:1`, … | Optional scopes to request, read by ASP.NET Core itself. They replace the default, `openid` and `profile`. |
| `DemoIdentity:Issuer`, `DemoIdentity:AlphaSubject`, `DemoIdentity:BetaSubject` | Optional finite-setup identity links. Supply all three, with an HTTPS issuer and distinct subjects. |
| `DataProtection:KeysDirectory` | Optional directory for the keys that protect the identity and antiforgery cookies. Without it the framework keeps them in the user's profile, which suits one developer machine. A container needs a persistent directory and replicas need a shared one, or a restart or another replica rejects the cookies. The sample doesn't encrypt the keys at rest. |

Point `ConnectionStrings__Setup` at a fresh, disposable database, give `ConnectionStrings__Access`,
`ConnectionStrings__Sales` and `ConnectionStrings__Inventory` the names and passwords of the three
logins to create, and run the finite setup. Login names are server-wide, so pick names no other
database on that server uses:

```bash
dotnet run --project samples/Wholesale/Api/Wholesale.Api.csproj -- --initialize-demo
```

This mode needs no OIDC configuration. It applies the Access, Inventory and Sales migrations,
seeds demonstration rows, then applies the Sales HTTP policies and
[creates and verifies the three logins](#restricted-logins-and-sales-row-security). It exits
without starting HTTP. Normal HTTP startup neither migrates nor seeds, and refuses an
unprovisioned database. Running setup again adds only what is missing: it changes no stored row,
including identity links made from other `DemoIdentity` input, and alters no existing login. A
login without a name or password, or invalid `DemoIdentity` input, fails before any migration. To apply migrations
only, run `dotnet ef database update`
on each module project with `ConnectionStrings__Setup` set; Sales also needs
`--context SalesDbContext`.

The seed creates `application-alpha`, a member of `wholesale-alpha` (`north-supply`) and
`wholesale-beta` (`south-supply`), and `application-beta`, a member of Beta only. Without
`DemoIdentity` input they link to the fictional `https://identity.test` and
`https://other-identity.test` issuers. For a real login, link your provider's issuer/subject
pair to an application user; requests never create users or link accounts by email.

## Run HTTP

Configure OIDC, HTTPS, the provider's `/signin-oidc` callback and its `/signout-callback-oidc`
post-logout redirect. Over plain HTTP the host redirects to HTTPS once it knows the HTTPS port,
from `HTTPS_PORT` or its own addresses. Remove
`ConnectionStrings__Setup`, because the HTTP host refuses to start with it, then run:

```bash
dotnet run --project samples/Wholesale/Api/Wholesale.Api.csproj -- --urls https://localhost:7443
```

Visit `/login` to sign in through OIDC and return to `/identity`. Without signing in,
`/organizations/north-supply/catalog` and `/organizations/south-supply/catalog` return 42 and 7
available `DEMO-NOTEBOOK` units. `?sku=` selects another SKU: an unknown SKU returns 404 and a
blank one returns 400. The default challenge uses cookies, so protected JSON API endpoints
return 401 instead of redirecting to the provider.

`POST /logout` with the antiforgery token ends the cookie session and then the provider's, through
the end-session endpoint in the provider's discovery document, and returns to `/health`. The token
goes in the `X-CSRF-TOKEN` header or, because the browser has to navigate to the provider, in a
form field named `__RequestVerificationToken`. The identity cookie keeps the ID token, which the
provider needs as `id_token_hint`; access and refresh tokens are not kept.

| Endpoint | Access |
| --- | --- |
| `/health`, `/health/live`, `/health/ready` | Anonymous, tenantless. `live` runs the `self` check; `ready` adds connectivity and required tables. |
| `/login` | Anonymous, tenantless; OIDC challenge returning to `/identity`. |
| `POST /logout` | Authenticated, tenantless; antiforgery-protected sign-out. |
| `/identity` | Authenticated, tenantless; the mapped application actor. |
| `GET /antiforgery` | Authenticated, tenantless; issues a token bound to the application actor. |
| `/organizations/{organization}/catalog` | Public Organization access for anonymous callers and non-members. |
| `/organizations/{organization}/identity` | Authenticated active member. |
| `/organizations/{organization}/stock/{sku}` | Authenticated active member; same read as the catalog. |
| `GET/PUT .../customers/{customerId}/profile` | Authenticated active member; versioned profile edit. |

Every selected Organization requires active membership unless the endpoint adds
`.AllowPublicOrganizationAccess()` ([metadata](HttpIntegration/PublicOrganizationAccessAttribute.cs));
`.AllowAnonymous()` alone grants no Organization access. Membership is checked for each request.
The endpoints answer with typed results, and every refusal of theirs is a
[problem details](https://www.rfc-editor.org/rfc/rfc9457) body with its status; the cookie handler's
401 has no body. The framework refuses a request it cannot
bind with 400: malformed or unmapped JSON gets a problem body with `errors`, while a bad query value
and a `null` body get no body.
The [exception handler](ContextExceptionHandler.cs) maps actor mapping failure to 403, a missing
Organization selection to 400 and an unknown or inaccessible Organization to 404.
[Program](Program.cs) composes the host, maps the endpoints and selects the Organization from the
route; [DemoComposition](DemoComposition.cs) holds the services and the middleware order (see
[selection utilities](../../../src/Gloaming.Tenancy/Gloaming.Tenancy.AspNetCore/README.md#optional-selection-utilities)).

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
Here and in the sections below, a database serialization failure or deadlock returns 500, not
409: it does not mean the version was stale.

## Membership administration

| Request | Behavior |
| --- | --- |
| `GET /organizations/{organization}/memberships/{membershipId}` | Status, revision and admin grant for an authorized administrator; otherwise 404. |
| `POST .../memberships/{membershipId}/suspend` | Suspends an active membership. Body: `{ "expectedRevision": 1 }`. |
| `POST .../memberships/{membershipId}/reactivate` | Reactivates a suspended membership at its current revision. |

Both POSTs return the current membership on 200. Stale revisions,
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
| `PUT /{draftId}/lines` | Batch edit: `expectedVersion`, `add` (lines), `change` (line edits), `remove` (line IDs), for example `{"expectedVersion":1,"add":[],"change":[{"lineId":"a2000000-0000-0000-0000-000000000002","quantity":2,"unitPrice":25}],"remove":[]}`. The module loads the draft only through the caller's Edit grant, so missing and inaccessible both return 404. |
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

## Restricted logins and Sales row security

The HTTP host runs only on the Access, Sales and Inventory logins. None is a superuser, has
BYPASSRLS, CREATEROLE, CREATEDB or REPLICATION, or belongs to another role; none owns a table, a
schema or the database, or holds `CREATE` on the database or its schemas. All keep `PUBLIC`'s
`TEMPORARY`; the Sales login needs it for the deployment verifier's probe and for the comparison of
the receipt table. Sales is registered with [PostgreSQL row
security](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md),
which supplies the admitted tenant before the first protected statement; its eight tables below each
have a tenant-equality policy.

| Login and table | Runtime privileges |
| --- | --- |
| Sales: `customer_profiles`, `customer_addresses`, `draft_orders`, `draft_order_lines` | SELECT, INSERT, UPDATE, DELETE |
| Sales: `draft_order_grants`, `audit_entries`, `command_receipts` | SELECT, INSERT |
| Sales: `customer_order_allowances` | SELECT, UPDATE |
| Sales: other tables, including inbox, outbox and workflows | None; the workers use their own logins |
| Access: `external_identities`, `organizations`, `memberships`, `audit_entries` | SELECT; UPDATE on `organizations (id)` and `memberships (status, revision)`; INSERT on `audit_entries` |
| Inventory: `stock_availability` | SELECT; no row security |

`--initialize-demo` migrates and seeds as the table owner, applies the Sales HTTP policies with
[`ApplyAsync`](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify),
then [creates each missing login](ApiLogins.cs) and grants its privileges in one transaction
through the sample's one [provisioning helper](../modules/Sales/Sales/RowSecurity/RuntimeLogin.cs).
A failed grant leaves the policies applied and no new login. An existing role is never altered, and
passwords are not rotated. The ordinary Sales migrations stay policy-free.

Every HTTP start refuses any connection string other than `Access`, `Sales` and `Inventory`, and the
database administrator's password in `Parameters:postgres-password`; other secret names are not
detected. It then runs the library's [deployment
verifier](../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#verify-the-deployment)
with the Sales login, checks that each login holds exactly its declared privileges, and [verifies
the Gloaming storage it registers for Sales](ApiStorage.cs) by [one
call](../../../src/Gloaming.StorageVerification/README.md); a failed check stops startup. The one
call compares `sales.command_receipts`, the only Gloaming table this host registers, with the DDL
text of the Gloaming version it runs on. It also repeats the checks of the deployment verifier,
because it covers everything registered. The sample keeps the verifier's own call for what only that
returns: the restrictive policies, any of which Sales refuses. The audit tables come from the
modules' EF models, and the worker verifies the Messaging tables. Row security enforces tenant
equality only; Sales grants still decide which drafts a member sees. The Sales module begins and
commits its own transactions, so the host opens none; a caller begins one only to read several
things from one snapshot.

## Proofs

[In-process tests](../Tests/Api) run this `Program` through `WebApplicationFactory` on PostgreSQL
Testcontainers, on the three restricted logins and without an OIDC provider. The
[runtime](../SystemTests/RuntimeTests.cs) and [browser](../SystemTests/BrowserTests.cs) tests run it
under the AppHost with the local Logto. See [development commands](../../../docs/development.md).
