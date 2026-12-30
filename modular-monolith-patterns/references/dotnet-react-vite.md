# .NET, React and Vite bootstrap profile

Apply this profile when the application selects native ASP.NET Core cookie/OIDC authentication,
PostgreSQL, a React/Vite frontend and Aspire orchestration. Follow [bootstrap](bootstrap.md)
and the [first-module walkthrough](first-module.md) for backend ownership. Existing repository
instructions and explicit owner choices take precedence. These are consumer implementation
defaults; Gloaming supplies no frontend package, generated template or required runtime.

## Pinned workspace and tooling

Use `src/portals/<portal>` for application source and private pnpm workspace packages under
`src/packages/`, which you create when a second portal needs shared code.
[Application structure](structure.md#where-hosts-go) says where the hosts go.
[Portals](portals.md) says which portals share a backend host, and owns login, cookies and the
development proxy. [Libraries and tools](libraries.md) owns
[npm version catalogs](libraries.md#one-version-per-npm-package),
[import rules](libraries.md#imports-between-portals-and-packages) and
[when to add Nx](libraries.md#when-to-add-nx).
Pin Node, pnpm, the .NET SDK, central NuGet versions and local .NET tools. Commit workspace,
orchestration npm and NuGet dependency locks. Include the AppHosts in locked solution restore.

Supply working editor configuration, manifests, root commands and matching CI checks together:

| Concern         | Starting behavior                                                                                                                                                                                                             |
| --------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Formatting      | Prettier for frontend/configuration; CSharpier for handwritten C#/project XML. Declare the generated API client, EF migrations, lock files and build output policies explicitly.                                              |
| C# spacing      | Enable IDE2003 through `.editorconfig` and Roslyn style verification. CSharpier preserves logical groups but does not infer them. Agent guidance asks for semantic grouping and keeps `else`, `catch` and `finally` attached. |
| Type-aware lint | Pin Oxlint and `oxlint-tsgolint`; enable `typescript/no-deprecated` and fail warnings. Cover application and shared workspace source. Use the installed React declarations' supported event types.                            |
| Git hooks       | Lefthook runs the quick checks on staged content, and commitlint on the message. Hooks preserve the user's index and working tree.                                                                                            |
| Install scripts | Use the policy supported by the pinned pnpm version. For pnpm 12, configure explicit `allowBuilds` entries for required packages; verify them during clean installation.                                                      |

Keep this commitlint configuration, including the two checks it turns off:

```js
export default {
  extends: ["@commitlint/config-conventional"],
  rules: {
    // Capitalization does not change the meaning of a conventional commit.
    "subject-case": [0],
    // A dependency update can name several packages and pass the default 100 characters.
    "header-max-length": [0],
  },
};
```

Accept a Renovate subject such as `chore(deps): update dependency vite to v8` and a capitalized one
such as `chore(deps): Bump dependency`; reject malformed messages through the same configuration in
hooks and CI. Pin tool versions in manifests rather than copying a dated dependency list from this
guide. See [type-aware lint setup](https://oxc.rs/docs/guide/usage/linter/type-aware.html)
and [pnpm build settings](https://pnpm.io/settings#allowbuilds).

Checking working-tree files by staged filename does not check the commit. A hook that has to check
it exports the index to a scratch folder and runs the staged configuration there. Keep a Git fixture
for both directions: a staged error fails despite an unstaged fix, and clean staged content passes
despite unfinished edits.

Use `eng/` for enduring verification/codegen helpers, preferably TypeScript for new durable
scripts. Document their runtime and invocation. Inventory temporary package bridges separately
with a removal condition; remove superseded one-off helpers. Keep workspace source visible to
Git/formatters/lint while excluding every nested `node_modules`, build output and generated cache.

Done: a frozen clean install and the scaffold's own formatting, type-aware lint and hook fixtures
pass without changing source or the index.

## Solution-owned orchestration

Create `orchestration/local/<Application>.Local.AppHost.csproj` as a `Microsoft.NET.Sdk`
executable with a C# entrypoint and the `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`
packages; Aspire 17 made `Aspire.AppHost.Sdk` obsolete. Add runnable projects by path with
`AddDotnetProject`, which builds them when the AppHost runs, so the AppHost needs no reference to
them; keep them in the solution so its build still covers them. Include the AppHost in the main
`.slnx` too. Pin the package versions and use standard
`Properties/launchSettings.json` for dashboard/telemetry ports and environment settings.
The [Aspire SDK](https://aspire.dev/get-started/aspire-sdk/) page describes the AppHost packages
and the CLI bundle, which C# AppHosts require.

When an isolated browser suite exists, add a sibling E2E AppHost and the shared class library that
[bootstrap](bootstrap.md#one-apphost-per-purpose) describes. Additional portals get
application-specific resource names and wiring.

Use an independent npm-locked Aspire CLI under `orchestration/local`, even though application
packages use pnpm. Document `npm ci --prefix orchestration/local` separately. Install workspace
dependencies once, then use `.WithPnpm(install: false)` for Vite resources. A root
`aspire.config.json` selects the default local project; commands/tests for other hosts always
pass their exact project path. Shared editor launch entries select hosts while project launch
profiles retain runtime settings. Reconcile editor-extension and command-line tool versions.

With Aspire CLI 17.0.2, write the central `Aspire.Hosting.AppHost` version as `17.0.2`. The exact
range `[17.0.2]` builds but fails CLI startup with "Could not parse Aspire.Hosting package version".
Keep the dependency lock and verify actual CLI startup for the selected toolchain; this is not a
general change to NuGet pinning.

Persist local PostgreSQL, identity-provider data, key storage and generated secret parameters.
Keep issuer/callback endpoints stable and explicitly migrate persisted identity configuration;
do not rely on an import at startup to change what already exists.
Preserve volume names and UserSecrets IDs during host/project moves.
Allocate application-specific names for a new scaffold rather than copying a consumer's
migration-specific volume names. Include pgAdmin locally, discovered through the dashboard;
disposable E2E stacks omit it.

Done: solution restore/build covers orchestration, the pinned CLI starts the selected host,
the finite Migrator gates backend readiness, and a restart preserves data and identity.

## Generated HTTP contracts

Use native .NET OpenAPI generation with `Microsoft.AspNetCore.OpenApi` and build-time
`Microsoft.Extensions.ApiDescription.Server`. Give JSON operations stable names, explicit
route parameters, success types and problem responses. A tenant parameter consumed only by
middleware must still appear in endpoint/OpenAPI metadata. Exclude browser redirect endpoints
from the JSON client contract.

Build-time schema generation executes the entrypoint with a mock server. Follow the native
[entry-assembly detection guidance](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/openapi/aspnetcore-openapi#customize-runtime-behavior-during-build-time-document-generation)
for `GetDocument.Insider` to bypass infrastructure startup/runtime secrets only during that
generation. Keep endpoint/service descriptions available. Normal startup still requires its
real database, identity and key configuration.

Generate a typed client from the API document. Keep application-owned TanStack Query caching and
mutation boundaries. Define root `generate:api` and non-writing `generate:api:check` commands; CI
builds the backend schema, checks generated-client drift, then type-checks and builds the frontend.
Handwritten API wrappers may compose generated types; DTO copies are not an additional contract
source.

The tool is [Orval](https://orval.dev) with its `fetch` client. It writes the types and one function
per operation, and adds no package to the browser. Each portal has an `orval.config.ts`:

```ts
import { defineConfig } from "orval";

export default defineConfig({
  shop: {
    input: "../../../openapi/shop.json", // written by the build of this portal's host
    output: {
      client: "fetch",
      target: "src/api/generated/shop.ts",
      schemas: "src/api/generated/model",
      clean: true, // the check then also reports a generated file that is no longer needed
      urlEncodeParameters: true,
      override: { mutator: { path: "./src/api/http.ts", name: "http" } },
    },
  },
});
```

- **`client: "fetch"`**: do not use the generated TanStack Query helpers. With the fetch function
  below, a generated query caches a 404 as a success. By default they also build the query key from
  the URL, without the [account and tenant](#frontend-ownership-and-state).
- **`urlEncodeParameters: true`**: without it, a route value that contains `/` changes the path.
- **`mutator`** names the portal's own fetch function, which every generated call goes through:

```ts
// src/api/http.ts
import { antiforgeryToken } from "./antiforgery"; // reads the token from the host

export async function http<T>(url: string, init: RequestInit): Promise<T> {
  const headers = new Headers(init.headers);
  if (init.method !== "GET") headers.set("X-CSRF-TOKEN", await antiforgeryToken());
  const response = await fetch(url, { ...init, headers });
  if (response.status === 401) location.assign("/auth/login");
  if (response.status === 401 || response.status >= 500) throw new Error(`HTTP ${response.status}`);
  const body = await response.text();
  const data: unknown = body ? JSON.parse(body) : undefined;
  return { data, status: response.status, headers: response.headers } as T;
}
```

The function expects JSON or an empty body; a download or a text answer needs its own call.

A generated function returns the status with the data and does not throw for a 404 or 409. So a
query or mutation function returns data only for the success status it expects. It throws for every
other status that it does not turn into a result of its own:

```ts
export async function submitOrder(order: PlaceOrder) {
  const result = await placeOrder(order);
  // ApiError is the application's own class. onError reads the status from it.
  if (result.status !== 200) throw new ApiError(result.status, result.data);
  return result.data;
}
```

Otherwise TanStack Query treats a refusal as success: it caches the problem details, or runs
`onSuccess`. Compare with the success status, as here. A function that lists the failures instead
returns an answer that the document does not name, such as a 403, as if it were the success data.
Name in the endpoint every status that a feature handles; the fetch function throws for the general
ones, 401 and those from 500.

In each portal, `generate:api` runs `orval`, and `generate:api:check` runs `orval --outdated`, which
writes nothing and fails when a file would change. The root commands run them in every portal, for
example with `pnpm -r run generate:api`.

Pin Orval's exact version. It releases often and an update can change the output, so review the
generated diff with the update. Most of its
[security advisories](https://github.com/orval-labs/orval/security/advisories) concern a hostile
document: generate only from your own API's document. pnpm 12 fails the install until `esbuild`,
which Orval brings, has an entry under `allowBuilds`; `esbuild: false` is enough.

Orval's documentation describes [OpenAPI 3.1](https://orval.dev/docs/guides/enums) and only
[parts of 3.2](https://orval.dev/docs/guides/stream-sse), so emit 3.1 instead of .NET 11's default
3.2: set
`<OpenApiGenerateDocumentsOptions>--openapi-version OpenApi3_1</OpenApiGenerateDocumentsOptions>`
in the API project (`AddOpenApi`'s `OpenApiVersion` does not change the build-time document).

By default, the document types a number as a number or a string, and the generated client as
`number | string`, because ASP.NET Core's
[web defaults](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/configure-options#web-defaults-for-jsonserializeroptions)
accept a number written as a string. In `ConfigureHttpJsonOptions`, set
`SerializerOptions.NumberHandling = JsonNumberHandling.Strict`. The document and the client then
type a number as a number, and the API answers 400 to a JSON body that sends a number as a string.

Done: generation succeeds without live PostgreSQL, cloud services or runtime secrets, and the
generated client compiles with every selected route parameter and response shape.

## Frontend ownership and state

A portal is a single-page application with
[TanStack Router](https://tanstack.com/router/latest/docs/overview) and TanStack Query. ASP.NET Core
stays the only server: a framework that renders on the server would add a second one, with its own
login and session handling. Form and table libraries are the application's choice.

```text
src/portals/shop/src/
  main.tsx              composition only
  routes/               one thin file per route
  features/orders/      the views, queries and mutations of one feature
src/packages/ui/        the layout, controls and Tailwind theme tokens that portals share
```

A route file reads the URL, loads the feature's query and shows the feature's view:

```tsx
// routes/orders.$orderId.tsx
export const Route = createFileRoute("/orders/$orderId")({
  loader: ({ context, params }) => context.queryClient.ensureQueryData(orderQuery(params.orderId)),
  component: () => <OrderPage orderId={Route.useParams().orderId} />,
});
```

From the second portal on, one private workspace package, `src/packages/ui`, holds everything visual
that is shared; with one portal, that code is in the portal. Routing, account state and business
behavior stay in the portal. Use shadcn's Base UI registry, pinned generation tooling and matching
application/package `components.json` aliases following its [monorepo
guide](https://ui.shadcn.com/docs/monorepo). Include shared component source in Tailwind scanning
and consume the controls in real views. Keep generator provenance/licenses.

Enable stable React Compiler transforms in development and production for the installed React
major, including linked workspace source. For `@vitejs/plugin-react` 6+, use
`reactCompilerPreset` through `@rolldown/plugin-babel`; follow the
[version-matched installation guide](https://react.dev/learn/react-compiler/installation).
Inspect representative optimizable application and shared-control output; a successful
Vite build alone does not establish that the compiler transformed linked source.

Include account identity and tenant/resource identity in scoped query keys. Reset view and
form state when the resource changes; version alone is insufficient because different resources
can have equal versions. Include identity plus version when resetting an editor to refreshed
server state, preserving the application's intended unsaved-edit behavior. Mutation invalidation
stays application-owned. Treat 403 membership revocation and 409 stale writes explicitly.

### Share login code from the second portal on

With one portal, nothing is shared: its fetch function and session code are files in that portal.
From the second portal on, move them to one small private workspace package,
`src/packages/portal-client`. It is the application's own code, not a Gloaming package, and it holds
four things:

- the fetch function that every generated call uses;
- the [antiforgery header](portals.md#cross-site-requests) on every changing request;
- the query that reads the session; its result, the account state, stays in the portal;
- the reaction to a 401 answer, as a callback.

Routing and what a person may see stay in the portal. So does the generated client, because portals
can have different backend hosts. Each portal creates the function that its generated client calls:

```ts
// src/portals/shop/src/api/http.ts, the file that `mutator` names
import { createPortalFetch } from "@app/portal-client";

export const http = createPortalFetch(() => location.assign("/auth/login"));
```

The package shares code, not a session: which portals share one follows from their
[backend host](portals.md#one-backend-host-per-trust-boundary).

Done: cached navigation between two resources with equal versions displays the correct data
and form values. Switching accounts cannot display another account's cached data; a suspended
membership loses protected access while any remaining account/organization access follows policy.

## Clean-consumer acceptance

Provide these root commands with the behavior above. Run against a clean checkout and record
the exact toolchain, Gloaming revision/version/archive source and outcomes:

1. Prepare the selected package source as described in [library integration](gloaming.md).
   Run `pnpm install --frozen-lockfile`, `npm ci --prefix orchestration/local` and
   `dotnet tool restore`, then locked solution restore from an initially empty NuGet package cache.
2. Run `pnpm format:check` and `pnpm lint`, plus the retained staged-content fixtures. Check
   both the capitalized conventional-commit example and an invalid message through commitlint.
3. Build the backend/native OpenAPI, run `pnpm generate:api:check`, then `pnpm check:web`,
   `pnpm check:e2e` and `pnpm build:web`. Include the shared packages in type/lint checks.
   Verify development and production compiler output for representative shared source.
4. Run native PostgreSQL integration/architecture checks through the finite Migrator and
   restricted runtime role. Include admission/direct Contracts rejection, registration races,
   stale writes, audit rollback and forbidden schema/audit SQL from [verification](verification.md).
5. Install Playwright Test's browser and Linux system dependencies where required. Run
   `pnpm test:e2e` against a sibling E2E AppHost with its own disposable PostgreSQL, identity
   configuration, key storage, secret parameters and ports.
   Cover actual OIDC/logout, CSRF, generated client operations, account changes, equal-version
   resource navigation and membership revocation.
6. Hold an exclusive E2E run lock from startup through teardown, refuse occupied ports and
   target the exact E2E AppHost. Retain ownership/recovery information after failed stop;
   verify the developer stack/data survive. Separately prove developer restart persistence.

Use Playwright Test for browser journeys and xUnit with Microsoft Testing Platform for new
.NET integration/architecture checks, preserving an existing application's selected runner.
Retain failure traces/screenshots and cleanup instructions.
Automate ongoing acceptance checks in consumer CI; label one-off or historical execution and
remote CI/deployment gaps in the handoff. A local browser result does not establish production
ingress, customer federation or another Gloaming capability's support.
