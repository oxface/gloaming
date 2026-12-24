# Wholesale local runtime

This Aspire AppHost runs PostgreSQL 18.6 with a `wholesale` database, the [API](../Api/README.md)
and a `demo-setup` resource that runs the API's finite setup once per AppHost start, before the
API. It needs the Aspire CLI version of the AppHost's `Aspire.Hosting.AppHost` package (the CLI's
bundle supplies the dashboard and orchestrator), .NET from root `global.json`, Docker Engine and
an HTTPS development certificate. Root `aspire.config.json` selects this AppHost, so run the
commands below from the repository root. The AppHost adds the API by project path and builds it
when the graph starts; `api` and `demo-setup` wait for that build, and `--no-build` skips only
the AppHost's own build.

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
| `LocalDevelopment:UseLocalIdentityProvider` | Default false. True adds a [local Logto](#optional-local-identity-provider) on `LocalDevelopment:LogtoPort` (default 58081) when the AppHost runs; publishing ignores it and asks for the external parameters. |
| `Parameters:demo-user-password` | Password of the local Logto's three users. Required with `UseLocalIdentityProvider=true`, instead of the external OIDC parameters. |
| `Parameters:access-runtime-password`, `Parameters:sales-runtime-password` | Required passwords of the API's two restricted logins. Keep them stable with retained storage. |

Only `demo-setup` receives the PostgreSQL administrator's connection, as `ConnectionStrings:Setup`;
the API receives only its two restricted logins.

## Start and initialize

The API runs only on two [restricted logins](../Api/README.md#restricted-logins-and-sales-row-security):
`wholesale_access` for Access and Inventory, and `wholesale_sales` for Sales under its row
security policies. Starting the graph runs `demo-setup` and, once it exits with 0, the API. The
AppHost reads the parameters that `aspire secret set` stored only in the `Development` environment,
and `aspire start` selects `Production`, where the API waits for them:

```bash
DOTNET_ENVIRONMENT=Development aspire start --no-build
aspire wait api
aspire describe
```

`describe` lists the `demo-setup` exit code and the API and dashboard addresses. `demo-setup` runs
the API's `--initialize-demo` as the administrator: it migrates and seeds, applies the Sales
policies and creates both logins. On retained storage it adds only what is missing, so it changes
no stored row and completes what a failed run left. It never alters an existing role: a changed
password or a login whose grants differ from the declared ones fails the run and the API does not
start, so keep the passwords unchanged or start again from a fresh volume. The API also refuses a
database whose logins or policies differ from the declared ones. The public
`/organizations/north-supply/catalog` then
returns 42 available units. Readiness
(`/health/ready`) checks connectivity and required tables, not seed completion. `aspire stop`
stops the graph; the named volume remains. [ServiceDefaults](../ServiceDefaults/README.md) sends
API telemetry to the dashboard, and `aspire otel traces api` (or `spans`, `logs`) reads it.

## Optional local identity provider

With `UseLocalIdentityProvider=true` the graph runs [Logto](https://docs.logto.io/logto-oss)
beside the API, through the Community Toolkit's
[Logto integration](https://aspire.dev/integrations/security/logto/logto-host/), in a `logto`
database of its own on the same PostgreSQL server:

```bash
aspire secret set LocalDevelopment:UseLocalIdentityProvider true
aspire secret set Parameters:demo-user-password <password>
DOTNET_ENVIRONMENT=Development aspire start --no-build
aspire wait api
```

Sign in through the API's HTTPS `/login` as `alpha`, `beta` or `unmapped`. Nothing needs a click in
Logto's console. The [`logto-provisioning`](Logto/LogtoProvisioner.cs) resource runs on each start,
before the API, and creates through Logto's Management API what is missing:

- closed registration, which Logto's server enforces;
- the three users, with fixed IDs that `demo-setup` links to the seeded users. `unmapped` has no
  link and receives 403;
- the role `wholesale-manager` for `alpha`. It only shows a `roles` claim: Wholesale takes
  authority from its own memberships;
- the web client `wholesale-bff`. Logto generates its ID and secret, and the API gets them from the
  resource. The client's redirect addresses follow the API's port.

The AppHost has the API request the scopes `openid`, `profile`, `email` and `roles`, through
`Authentication:Schemes:oidc:Scope`: Logto leaves the `email` and `roles` claims out of the ID token
unless their scopes are requested.

An existing user keeps its password, so delete the volume, as below, to change `demo-user-password`.

Logto's admin console is at the `admin` address of the `logto` resource, which `aspire describe`
lists beside the issuer's. It has no account: the first visitor registers its administrator. The
sample needs none.

Setup stores the issuer, `https://localhost:<LogtoPort>/oidc`, in Access links, so keep the port
stable for retained data. Setup skips Access once an organization is stored, so on a kept volume it
does not update the links from a provider's issuer and subject to a user. A volume that was seeded
with another provider or port therefore answers every login with 403. After an update of the
Logto image, Logto can refuse to start on the older tables of a kept volume. In both cases stop the
graph and delete the volume, `wholesale.apphost-<hash>-postgres-data`:

```bash
aspire stop
docker volume ls --filter name=wholesale.apphost
docker volume rm <volume>
```

`aspire start --isolated` randomizes ports; pair it with `UseDataVolume=false`.

### Beyond this sample

This Logto is for one developer machine. A production deployment also needs:

- **Addresses:** public HTTPS `ENDPOINT` and `ADMIN_ENDPOINT`, and `TRUST_PROXY_HEADER=1` behind a
  proxy that terminates TLS ([configuration](https://docs.logto.io/concepts/core-service/configuration)).
- **Registration:** a new Logto lets everybody register. Here only the provisioning closes it, so a
  production deployment has to close it itself, before the address is public.
- **Console:** the first visitor of the admin address becomes its administrator, so keep that
  address private.
- **Database:** a login of its own instead of the PostgreSQL administrator. Seeding needs
  `CREATEROLE`. Client secrets and signing keys are readable in the database, so read access to it,
  or to a backup, is administrator access.
- **Client secret:** provisioned once and kept in the platform's secret store, not read at each start.
- **Upgrades:** `alteration deploy` with the new image before it starts
  ([upgrading](https://docs.logto.io/logto-oss/upgrading-oss-version)).
- **Mail:** a mail connector, if customers register or reset passwords themselves.

### Trust the development certificate

Trust the development certificate for browsing, `RuntimeTests`, the browser tests and the local Logto,
which the AppHost and the API call over HTTPS. On Windows and macOS run
`dotnet dev-certs https --trust`. On Linux, install `libnss3-tools` if `certutil` is missing, then
run as the test user:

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
