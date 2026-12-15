# Wholesale reference application

Wholesale composes Access, Sales and Inventory through their public Contracts and
separate module-owned persistence. Run its [Api](Api/README.md), [Worker](Worker/README.md) and
finite setup/maintenance roles. [AppHost](AppHost/README.md) orchestrates local PostgreSQL,
optional Keycloak and the API; it never runs migrations/seeds as an API startup side effect.

Wholesale projects are not packable: no solution project packs unless
[`src/Directory.Build.props`](../../src/Directory.Build.props) opts in a Gloaming library.
The solution builds the application and its suites for adoption coverage. The
[local NuGet pack command](../../eng/release/README.md) delivers the library projects under `src/`.

| Product path | Supported behavior |
| --- | --- |
| API authentication and Organization routes | Native cookie/OIDC identity mapping, current membership admission, public catalog, scoped identity and protected profile changes with accepted-change audit. |
| API Sales drafts | Private permitted lists/reads, creation, add/change/remove lines, root-version concurrency and submission with required local allowance reservation. |
| Worker `--transport broker` | Durable stock issues, compensating two-line reservations, broker intake, inbox/outbox processing, deadlines, operator compensation retry and restricted Sales dispatch/reply roles. |
| Worker `--transport local` | The same reservation business policy using public module intake Contracts and independent native transactions, without connecting to a broker. |
| Worker `--role inventory` | Open, receive, issue and read stock positions through the existing Inventory commands/inline queries. |
| Worker `--regenerate-stock` | Explicit existing-target stock regeneration, terminal outcome, cancellation and indeterminate-commit outcomes. |

The normal API's finite `--initialize-demo` applies the Access, Sales and Inventory migrations and
seeds known Access/catalog/customer/draft data plus a EUR 1000 allowance for each sample customer.
Setup supports a disposable database, not repeatable reconciliation of production data. Inventory
operator commands use the worker's restricted Inventory login on that existing storage;
they neither migrate nor seed. See [worker operations](Worker/README.md#module-operations).

Each module context and the Sales outbox policy context have one migration. Before 1.0, a schema
change regenerates that migration, or edits the hand-written policy migration, instead of adding a
forward one, so recreate sample databases after an update.

All new draft writes require authentication, active Organization admission and actor-bound
antiforgery. Creation grants the creating human its native module Edit permission; changes and
submission load the draft only through the caller's Edit grant, inside the transaction that
saves them. A failed allowance
reaction rolls back both draft and allowance. Changing a draft is a proposal until save/commit.
The sample supplies initial allowances through finite setup; it supplies no allowance
administration product or general permission engine.

The HTTP host runs only on two [restricted logins](Api/README.md#restricted-logins-and-sales-row-security),
never as the database owner, and every Sales profile and draft operation, including create and
submit, runs under PostgreSQL row security. Finite setup creates the logins; every startup
verifies them. The worker's workflow roles, Inventory operator commands and stock regeneration run
on the [worker's two logins](Worker/README.md), which its finite `--role setup` creates; broker
dispatch and reply processing use their own. Every Wholesale login is created and verified by the
[same helper](modules/Sales/Sales/RowSecurity/RuntimeLogin.cs), and every Wholesale runtime path
refuses to proceed on a superuser or table-owner login.

[Wholesale.IntegrationTests](IntegrationTests/README.md) owns application integration and
capability scenarios. Finite child processes preserve crash/recovery assertions; the product
does not reference this support code. Modules retain their owned migrations and literal payloads.
Runtime/browser proofs stay in Wholesale.SystemTests because they own actual
Aspire/Keycloak/Chromium lifetimes.

Independent technical examples live beside their Gloaming families under src/ and do not
depend on Wholesale. See the [test map](../../tests/README.md) for proof ownership.
