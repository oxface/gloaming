# Wholesale local runtime

This Aspire AppHost runs PostgreSQL 18.6 with a `wholesale` database, the [API](../Api/README.md)
and a `demo-setup` resource that runs the API's finite setup. Both start only when started
explicitly. It needs the Aspire CLI version of the AppHost's `Aspire.Hosting.AppHost` package
(the CLI's bundle supplies the dashboard and orchestrator), .NET from root
`global.json`, Docker Engine and an HTTPS development certificate. Root `aspire.config.json`
selects this AppHost, so run the commands below from the repository root. The AppHost adds the
API by project path and builds it when the graph starts; `api` and `demo-setup` wait for that
build, and `--no-build` skips only the AppHost's own build.

```bash
aspire_version="$(DOTNET_NOLOGO=true dotnet msbuild samples/Wholesale/AppHost/Wholesale.AppHost.csproj -getProperty:AspireHostingSDKVersion -nologo)"
dotnet tool install --global Aspire.Cli --version "$aspire_version"
dotnet dev-certs https
dotnet build Gloaming.slnx
```

The build records where the bundle's orchestrator and dashboard are, and extracts the bundle
first if it finds none (into `~/.aspire` when no Aspire CLI is installed). To run a build made on
another machine, extract the same bundle to the same place first, as CI's `app` job does:
`aspire setup --install-path ~/.aspire`.

## Configure

Set these with `aspire secret set <key> <value>` or another configuration provider. The AppHost
reads `~/.aspire/secrets/<UserSecretsId>/Development.json`. On first use Aspire copies the
project's `dotnet user-secrets` there once; later user-secrets edits to a copied key have no effect.

| Key | Purpose |
| --- | --- |
| `Parameters:postgres-password` | Required database password. |
| `Parameters:oidc-authority`, `Parameters:oidc-client-id` | External OIDC authority and client, passed to the API. Required unless `UseLocalIdentityProvider=true`. Any HTTPS authority serves the public endpoints; a real login also needs an identity link (see the [API guide](../Api/README.md)). |
| `LocalDevelopment:UseDataVolume` | Default true: a named data volume. False uses ephemeral storage. |
| `LocalDevelopment:UseLocalIdentityProvider` | Default false. True adds a local Keycloak on `LocalDevelopment:KeycloakPort` (default 58081). |
| `Parameters:access-runtime-password`, `Parameters:sales-runtime-password` | Required passwords of the API's two restricted logins. Keep them stable with retained storage. |

Only `demo-setup` receives the PostgreSQL administrator's connection, as `ConnectionStrings:Setup`;
the API receives only its two restricted logins.

## Start and initialize

The API runs only on two [restricted logins](../Api/README.md#restricted-logins-and-sales-row-security):
`wholesale_access` for Access and Inventory, and `wholesale_sales` for Sales under its row
security policies. On a fresh database, start the graph, run `demo-setup` once, then start the API:

```bash
aspire start --no-build
aspire wait wholesale
aspire resource demo-setup start
aspire wait demo-setup --status down
aspire describe demo-setup
aspire resource api start
aspire wait api
aspire describe
```

`describe` lists the `demo-setup` exit code, which must be 0, and the API and dashboard addresses.
Starting the graph neither migrates, seeds nor starts the API. `demo-setup` runs the API's
`--initialize-demo` as the administrator: it migrates and seeds, applies the Sales policies and
creates both logins. It never alters an existing role, so keep the passwords unchanged. Its
migrations, seeds and policies commit separately, so a failed run can leave partial setup that
rerunning cannot repair; start again from a fresh volume. On retained storage start only the API,
which refuses a database whose logins or
policies differ from the declared ones. The public `/organizations/north-supply/catalog` then
returns 42 available units. Readiness
(`/health/ready`) checks connectivity and required tables, not seed completion. `aspire stop`
stops the graph; the named volume remains. [ServiceDefaults](../ServiceDefaults/README.md) sends
API telemetry to the dashboard, and `aspire otel traces api` (or `spans`, `logs`) reads it.

## Optional local identity provider

With `UseLocalIdentityProvider=true`, supply `Parameters:keycloak-password`,
`Parameters:oidc-client-secret` and `Parameters:demo-user-password` instead of the external OIDC
parameters. The graph imports the [Keycloak 26.8.0 realm](Keycloak/wholesale-realm.json) with the
`wholesale-bff` client and users `alpha`, `beta` and `unmapped`. Sign in through the API's HTTPS
`/login`. `demo-setup` links `alpha` and `beta` to the seeded users; `unmapped` has no link and
receives 403 even though its email matches `alpha`. Setup stores the issuer, including its port,
in Access links, so keep the port stable for retained data. `aspire start --isolated` randomizes
ports; pair it with `UseDataVolume=false`. Trust the development certificate for browsing,
`RuntimeTests` and the browser tests. On Windows and macOS run `dotnet dev-certs https --trust`. On Linux, install
`libnss3-tools` if `certutil` is missing, then run as the test user:

```bash
nss_db="${XDG_DATA_HOME:-$HOME/.local/share}/pki/nssdb"
if [[ -d "$HOME/.pki/nssdb" ]]; then nss_db="$HOME/.pki/nssdb"; fi
mkdir -p "$nss_db"
if [[ ! -f "$nss_db/cert9.db" ]]; then certutil -N --empty-password -d "sql:$nss_db"; fi
export DOTNET_DEV_CERTS_NSSDB_PATHS="$nss_db"
export SSL_CERT_DIR="$HOME/.aspnet/dev-certs/trust:${SSL_CERT_DIR:-/etc/ssl/certs}"
dotnet dev-certs https --trust
dotnet dev-certs https --check --trust
```
