# .NET, React and Vite bootstrap profile

Apply this profile when the application selects native ASP.NET Core cookie/OIDC authentication,
PostgreSQL, a React/Vite frontend and Aspire orchestration. Follow [bootstrap](bootstrap.md)
and the [first-module walkthrough](first-module.md) for backend ownership. Existing repository
instructions and explicit owner choices take precedence. These are consumer implementation
defaults; Gloaming supplies no frontend package, generated template or required runtime.

## Pinned workspace and tooling

Use `apps/<portal>` for application source and private pnpm workspace packages under `packages/`.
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
| Formatting      | Prettier for frontend/configuration; CSharpier for handwritten C#/project XML. Declare generated API types, EF migrations, lock files and build output policies explicitly.                                                   |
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

With Aspire CLI 17.0.2, the observed central `Aspire.Hosting.AppHost` version form is `17.0.2`:
`[17.0.2]` builds but fails CLI startup with "Could not parse Aspire.Hosting package version".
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

Generate reviewed frontend types from the API document and consume them through a typed client.
Keep application-owned TanStack Query caching and mutation boundaries. Define
root `generate:api` and non-writing `generate:api:check` commands; CI builds the backend schema,
checks generated-client drift, then type-checks and builds the frontend. Handwritten API
wrappers may compose generated types; DTO copies are not an additional contract source.

The tools are `openapi-typescript` and `openapi-fetch`, both from one project. Its maintainer
[publishes no more versions](https://github.com/openapi-ts/openapi-typescript/issues/2874), security
fixes included, and asks users to move to another generator, without naming one.
`openapi-typescript` documents OpenAPI 3.0 and 3.1, so emit 3.1 instead of .NET 11's default
3.2: set
`<OpenApiGenerateDocumentsOptions>--openapi-version OpenApi3_1</OpenApiGenerateDocumentsOptions>`
in the API project (`AddOpenApi`'s `OpenApiVersion` does not change the build-time document).
It declares TypeScript 5 and fails on TypeScript 7. Give it a workspace package of its own,
`packages/api-types`, with the older compiler from a
[named catalog](libraries.md#one-version-per-npm-package). That package holds only the generator,
which writes the types into each portal; they compile there with TypeScript 7. Call the generator
only from the two commands above, and `openapi-fetch` only in the API client, so that each can be
replaced in one place.

Done: generation succeeds without live PostgreSQL, cloud services or runtime secrets, and the
generated client compiles with every selected route parameter and response shape.

## Frontend ownership and state

A portal is a single-page application with
[TanStack Router](https://tanstack.com/router/latest/docs/overview) and TanStack Query. ASP.NET Core
stays the only server: a framework that renders on the server would add a second one, with its own
login and session handling. Form and table libraries are the application's choice.

```text
apps/shop/src/
  main.tsx              composition only
  routes/               one thin file per route
  features/orders/      the views, queries and mutations of one feature
packages/ui/            the layout, controls and Tailwind theme tokens that portals share
```

A route file reads the URL, loads the feature's query and shows the feature's view:

```tsx
// routes/orders.$orderId.tsx
export const Route = createFileRoute("/orders/$orderId")({
  loader: ({ context, params }) => context.queryClient.ensureQueryData(orderQuery(params.orderId)),
  component: () => <OrderPage orderId={Route.useParams().orderId} />,
});
```

One private workspace package, `packages/ui`, holds everything visual that is shared. Routing,
account state and business behavior stay in the portal. Use shadcn's Base UI registry, pinned
generation tooling and matching application/package `components.json` aliases following its
[monorepo guide](https://ui.shadcn.com/docs/monorepo). Include shared component source in
Tailwind scanning and consume the controls in real views. Keep generator provenance/licenses.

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

With one portal, nothing is shared: its API client and session code are files in that portal. From
the second portal on, move them to one small private workspace package, `packages/portal-client`. It
is the application's own code, not a Gloaming package, and it holds four things:

- the API client;
- the [antiforgery header](portals.md#cross-site-requests) on every changing request;
- the query that reads the session; its result, the account state, stays in the portal;
- the reaction to a 401 answer, as a callback.

Routing and what a person may see stay in the portal. So do the generated types, because portals can
have different backend hosts. A portal passes its own:

```ts
import type { paths } from "./schema"; // generated from this portal's API

export const api = createPortalClient<paths>(() => location.assign("/auth/login"));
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
