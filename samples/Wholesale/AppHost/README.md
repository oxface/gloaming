# Wholesale local runtime

This editable sample AppHost composes PostgreSQL 18.6, its `wholesale` database, the existing
HTTP API and a manually started `demo-setup` command. It requires the pinned Aspire CLI
13.6.5, .NET from root `global.json`, a Docker-compatible engine and a native HTTPS
development certificate. Root `aspire.config.json` selects this AppHost. Explicit `--apphost` paths also work.

```bash
aspire_version="$(DOTNET_NOLOGO=true dotnet msbuild samples/Wholesale/AppHost/Wholesale.AppHost.csproj -getProperty:AspireHostingSDKVersion -nologo)"
dotnet tool install --global Aspire.Cli --version "$aspire_version"
dotnet dev-certs https
dotnet restore Gloaming.slnx
dotnet build Gloaming.slnx --no-restore
```

If a matching CLI is already installed, use it. The
[native package](https://www.nuget.org/packages/Aspire.Cli/13.6.5) supports the pinned install
command. Native project-path references select the API without generated application types.
Build the solution before using `--no-build`; the AppHost itself has no API project reference.
Do not rebuild running resources; stop the graph first.

Keep Aspire hosting/testing packages and the AppHost SDK aligned. CI and the install
command obtain the CLI version from the native AspireHostingSDKVersion MSBuild property.
Review the SDK attribute when upgrading Aspire; it is independent of package updates.

## Configure

Supply these through normal AppHost configuration (user secrets, environment or your usual
secret provider). Environment variables use double underscores.

| AppHost key | Purpose |
| --- | --- |
| `Parameters:postgres-password` | Required secret database password. Keep stable when reusing the named volume. |
| `Parameters:oidc-authority` | Required HTTPS authority passed to the API's native OIDC configuration. |
| `Parameters:oidc-client-id` | Required authorization-code client identifier passed to the API. |
| `LocalDevelopment:UseDataVolume` | Defaults to true. False uses ephemeral PostgreSQL storage for a disposable graph. |
| `LocalDevelopment:UseLocalIdentityProvider` | Defaults to false. True adds the local HTTPS Keycloak realm instead of external authority/client parameters. |
| `LocalDevelopment:UseSalesRowSecurity` | Defaults to false. True selects separate restricted runtime logins and explicit setup/API startup, described below. |
| `Parameters:access-runtime-password`, `Parameters:sales-runtime-password` | Separate secret runtime passwords, required in Sales RLS mode. Keep stable with retained storage. |
| `LocalDevelopment:KeycloakPort` | Local provider port, default 58081. Keep stable with retained Access mappings. Isolated/test graphs randomize ports. |

For example, set secrets with `dotnet user-secrets set --project
samples/Wholesale/AppHost/Wholesale.AppHost.csproj KEY VALUE` using your values.
Do not commit credentials. For Podman set `ASPIRE_CONTAINER_RUNTIME=podman` and `DOCKER_HOST`
to your rootless socket. The ordinary graph supplies its database connection as
`ConnectionStrings:Access` to API and setup. The optional RLS graph separates provisioning
and runtime credentials. All three modules register their own contexts.

The provider-free runtime test uses inert `https://identity.test` settings solely for public requests.
For external authentication configure the API's
`Oidc:ClientSecret` if required, provision an exact external issuer/subject pair against an
application user and register the discovered HTTPS `/signin-oidc` callback. This graph does
not provision your external provider. See [HTTP configuration](../Api/README.md).

## Optional local identity provider

Set `LocalDevelopment:UseLocalIdentityProvider=true` and provide these secret AppHost
parameters through your usual configuration provider:

| Key | Purpose |
| --- | --- |
| `Parameters:postgres-password` | The existing database credential. |
| `Parameters:keycloak-password` | Local Keycloak administrator credential. |
| `Parameters:oidc-client-secret` | Local confidential `wholesale-bff` client secret. |
| `Parameters:demo-user-password` | Disposable password shared by `alpha`, `beta` and `unmapped` demo accounts. |

External `oidc-authority`/`oidc-client-id` parameters are not needed in this mode. The graph
uses Keycloak 26.8.0 and the explicitly pinned preview hosting integration, native HTTPS
certificate handling and an ephemeral realm import. Its exact browser callback uses
Aspire's localhost network context, so container endpoint translation cannot replace the
browser's hostname. There is no redirect wildcard or backchannel certificate bypass.

For normal local use, start without `--isolated` to retain the configured stable provider port:

```bash
aspire start --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --no-build --non-interactive
aspire wait keycloak --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive --timeout 90
```

Skip the repeated start command below if this graph is already running. Continue with
explicit `demo-setup` on a fresh database and check its exit 0 before
using demo rows. Setup maps actual imported subjects and the allocated realm issuer to the
two existing application users. Visit the API's discovered HTTPS `/login`, sign in as
`alpha` or `beta`, and the native callback returns to `/identity`. Alpha belongs to both
Organizations; Beta belongs only to South. `unmapped` has no application link and receives
403 after provider login, even though its email matches Alpha. Registration is disabled;
requests never provision accounts or link email addresses.

The provider is ephemeral and reimports the exact callback each session. PostgreSQL data
may be retained. A stable issuer preserves its existing mappings; if the authority changes
(including its port), update application links explicitly rather than rerunning seed setup.
For a throwaway `--isolated` graph choose `UseDataVolume=false`, since its randomized issuer
must not silently change retained Access data. Browser tests use that fully disposable mode.
Trust the native development certificate for manual browsing and Playwright. Both the
browser and the API's OIDC backchannel validate development HTTPS. On Linux, install
`libnss3-tools` if `certutil` is missing and run the following as the user running the tests:

```bash
nss_db="${XDG_DATA_HOME:-$HOME/.local/share}/pki/nssdb"
if [[ -d "$HOME/.pki/nssdb" ]]; then
  nss_db="$HOME/.pki/nssdb"
fi
mkdir -p "$nss_db"
if [[ ! -f "$nss_db/cert9.db" ]]; then
  certutil -N --empty-password -d "sql:$nss_db"
fi
export DOTNET_DEV_CERTS_NSSDB_PATHS="$nss_db"
export SSL_CERT_DIR="$HOME/.aspnet/dev-certs/trust:${SSL_CERT_DIR:-/etc/ssl/certs}"
dotnet dev-certs https --trust
dotnet dev-certs https --check --trust
```

This sets up Chromium's NSS store and the OpenSSL trust path in the same shell.
On Windows and macOS use `dotnet dev-certs https --trust` for the system trust store.

## Draft-order performance

The opt-in [k6 workload](../SystemTests/Performance/draft-orders.ts)
runs beside the normal Wholesale browser tests. It uses the same disposable
Aspire topology, PostgreSQL row security and Keycloak. Install the matching
Chromium for this test project as for the browser suite. The test creates a fixed
dataset of 512 orders per tenant, logs in through HTTPS, and warms both queries
before measurement. k6 drives the private container-network HTTP endpoint with
the disposable authenticated session. Both scenarios check the exact visible
orders, totals and count. k6 offers four requests per second to each page for
20 seconds and records separate first-page and deeper-page timings.

```sh
npm run perf:wholesale
```

`.artifacts/performance/wholesale/` then contains native `measured.html`, `summary.json`, workload
metadata and AppHost diagnostics. k6 correctness thresholds and its exit code
determine the result. Latencies are reported for comparison. The session fixture
uses a separate temporary directory that is removed after the run.

Set `Performance__LiveDashboard=true` for an interactive local run. Open the
dynamic address in `dashboard.txt` inside the current report directory. Close
the tab once load finishes so k6 can exit. Unattended runs export the same HTML
with the listener disabled. [k6 web dashboard](https://grafana.com/docs/k6/latest/results-output/web-dashboard/)

The [performance test](../SystemTests/DraftOrderPerformance.cs)
adds the Toolkit's k6 resource to the disposable graph before Aspire builds it.
The test supplies the workload, API origin and private session fixture. Its
[`WithK6Reports` extension](../SystemTests/K6ReportExtensions.cs)
sets the report mount, HTML export and optional dashboard. The runtime, browser,
and performance tests launch `api` and `demo-setup` from the API output for
their built configuration.

## Optional Sales RLS graph

Set `LocalDevelopment:UseSalesRowSecurity=true` and supply the two runtime password parameters.
This selects the [seven-table Sales HTTP composition](../Api/README.md#optional-sales-http-row-security)
for profile/draft reads and writes, including accepted profile audit and read-only submission
receipts. Access/Inventory uses
`wholesale_access`; Sales uses `wholesale_sales`. Both are non-owner logins without superuser,
BYPASSRLS, role-creation or database-creation rights. Transport and other Sales tables remain
outside this HTTP lane; within-tenant resource predicates remain necessary.

In this mode **both `demo-setup` and `api` require explicit start**. On a fresh database:

```bash
aspire start --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --no-build --non-interactive
aspire wait wholesale --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive --timeout 90
aspire resource demo-setup start --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
aspire wait demo-setup --status down --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive --timeout 90
aspire describe demo-setup --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
```

Confirm `demo-setup` finished with exit 0, then start the API:

```bash
aspire resource api start --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
aspire wait api --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive --timeout 90
```

The finite `--initialize-rls-demo` command creates the two named logins, migrates/seeds the
ordinary modules using its separate `ConnectionStrings:Setup` authority, grants Access/catalog
rights, then applies the Sales HTTP policy migration, grants the Sales runtime role and checks
both runtime roles.
Role creation uses PostgreSQL identifier/literal formatting. Existing roles are never altered.
This is one-shot disposable-demo provisioning, not production role management, password rotation,
upgrade/backfill or repeatable reconciliation. Failure after role creation can leave partial
setup; inspect the failure and use a new disposable database rather than rerunning seed blindly.

On retained storage with the [restricted runtime grants](../Api/README.md#optional-sales-http-row-security),
start the graph and then start **only the API**; do not run setup again. If the Access login has
blanket table grants, the database owner must replace them with the documented grants, or you
can provision a fresh disposable PostgreSQL instance. Password changes do not update existing
PostgreSQL logins. Keep the same parameters or perform an independently authorized rotation.
Local Keycloak mode remains available; its issuer/subject inputs flow to the same explicit
setup process.

The API receives password-free endpoint/username references plus separate secret password
parameters. The HTTP sample uses Npgsql's connection-string builder to escape password values,
including quotes/semicolons. No provisioning connection is referenced by the API. Its known
inherited setup/migration/admin-parameter environment keys are explicitly emptied; a startup
guard rejects nonempty provisioning credentials in the RLS HTTP host. Keep other administrative
secrets out of the API environment too; this is not a sandbox against arbitrary host secrets.

Starting the graph alone creates no application logins, module schemas, RLS policies or seed rows. Normal HTTP startup
only checks the finite runtime roles/catalog before accepting requests. The opt-in uses the
same middleware ordering, transaction ownership and Gloaming interfaces as the default graph.
The default graph uses a single-credential composition and does **not** claim RLS.

See [runtime proofs](../SystemTests/RowSecurityRuntimeTests.cs) and [browser proofs](../SystemTests/BrowserTests.cs) for executable composition.

## Start and explicitly initialize

The following workflow is for `UseSalesRowSecurity=false`; use the section above when selected.

Run from the repository root after configuration:

```bash
aspire start --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --no-build --non-interactive
aspire wait wholesale --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive --timeout 90
aspire wait api --status up --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive --timeout 90
aspire describe --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
```

`describe` supplies actual dynamic HTTP/HTTPS API and dashboard addresses; no fixed port is
assumed. On a fresh database `/health/live` is 200 and `/health/ready` is 503. Starting the
graph does not run `demo-setup`, apply module migrations or create demo rows. Native database
creation is separate from schema migration. For a fresh disposable database, explicitly run:

```bash
aspire resource demo-setup start --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
aspire wait api --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive --timeout 90
aspire describe demo-setup --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
```

Check setup finished with exit 0. Readiness checks table presence and can become healthy
before seed work finishes; it is not a setup completion signal. The resource runs the existing finite `--initialize-demo` mode,
applies each module's own migrations/history and explicitly seeds its demonstration rows.
Then the public `/organizations/north-supply/catalog` and `/organizations/south-supply/catalog`
return 42 and 7 available units. Setup is not repeatable reconciliation; rerunning it against
populated demo rows fails. On retained storage the API may already be ready; don't run setup
just because a new AppHost session was started.

Default PostgreSQL storage is a retained named volume. Stopping the graph stops/removes its
session resources but preserves this volume; it does not drop module data. Changing a
configured password does not reset a previously initialized PostgreSQL volume. Select
ephemeral storage before starting a throwaway proof instead of deleting personal volumes.

## Health, telemetry and shutdown

`/health` remains the old liveness alias. `/health/live` checks only the process's self check;
`/health/ready` also checks database connectivity and the seven module tables used by the
sample. These anonymous/tenantless endpoints perform no writes. Readiness is not a migration
checksum, seeded-data, tenant-authorization or identity-provider check.

The host's [ServiceDefaults](../ServiceDefaults/README.md) registers native telemetry;
Aspire provides OTLP configuration. After sending a catalog request, inspect the dashboard
or use these commands (export delivery is asynchronous):

```bash
aspire otel traces api --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
aspire otel spans api --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
aspire otel logs api --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
aspire stop --apphost samples/Wholesale/AppHost/Wholesale.AppHost.csproj --non-interactive
```

Native telemetry preserves request/database trace relationships and correlates error logs.
Metrics are configured too; CLI 13.6.5 exposes traces/spans/logs, so use the dashboard for
metrics. The runtime test independently proves database-outage readiness 503, liveness 200
and failed business reads. There is no automatic repair, global HTTP retry policy or custom
shutdown worker. Local stop/cleanup was verified; exporter-outage delivery guarantees,
production deployment, external providers and proxy/subdomain sessions remain separate proofs.

See [test commands](../../../docs/development.md). AppHost, health and ServiceDefaults
are consumer-owned setup examples; [application patterns](../../../modular-monolith-patterns/README.md)
describe how to apply the structure in another repository.
