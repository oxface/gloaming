# Development and verification

Library packages, contracts and adoption tests live under src/Gloaming.{Family}/.
[Wholesale](../samples/Wholesale/README.md) is the reference application, with Access, Sales
and Inventory plus native API, worker, migration/setup and Aspire composition.

## Build

Use the .NET SDK selected by global.json and Node selected by the tooling package manifests.
The SDK uses `patch` roll-forward: prefer the specified version, or use a later installed
patch in the same feature band when that version is absent. CI installs the specified SDK
instead of resolving a moving latest-patch channel. Update the version in global.json to
change the SDK installed by CI. The SDK major matches the libraries' target framework: the
net10.0 tests run on the runtime that the .NET 10 SDK installs, so a new SDK major comes with
the retarget rather than as a separate update. The same holds for the .NET release-train
packages (Microsoft.Extensions, ASP.NET Core, EF Core, Npgsql and `dotnet-ef`): Dependabot
proposes their minor and patch updates only.

The root [NuGet configuration](../nuget.config) clears the package sources that a machine's own
NuGet configuration adds and restores every solution package from NuGet.org, so an extra or
unreachable feed there neither supplies a package nor breaks restore. Packages already in the
global packages folder are reused whichever feed supplied them.

Restore the pinned tools and dependencies:

~~~bash
dotnet tool restore
npm ci --ignore-scripts
npm ci --prefix eng/repository --ignore-scripts
npm ci --prefix modular-monolith-patterns --ignore-scripts
dotnet restore Gloaming.slnx
npm exec --offline --prefix eng/repository -- lefthook install
~~~

The last command installs the Git hooks that run before each commit. Staged paths select the
checks, which then read the working-tree contents, not the staged snapshot; see
[local commit checks](../eng/repository/README.md#local-commit-checks).

Run the day-to-day commands from the repository root. Test projects belong to a suite by
name; the [test guide](../tests/README.md#suites) lists them.

| Task | Command |
| --- | --- |
| Build the full solution | `dotnet build Gloaming.slnx --no-restore` |
| Run the Fast suite (`*.Tests`) | `npm test` |
| Run Fast and Library tests affected by your changes | `npm run test:affected` |
| Run the Library suite (`*.IntegrationTests`) | `npm run test:integration` |
| Run the Wholesale system and browser suite | `npm run test:wholesale` |
| Run selected test projects | `npm run nx -- run-many -t test -p MessagingInboxPostgres.IntegrationTests` |
| Run the Fast suite and tooling checks | `npm run verify` |
| Run the performance suites | `npm run perf` |
| Start Wholesale with the configured AppHost | `aspire start` |

`npm run nx -- show projects -t test` and `npm run nx -- show projects -t performance`
list the selectable projects. Nx builds a selected project's dependencies before its tests.

[Validate pull requests and main](../.github/workflows/ci.yml) runs on ready PRs and pushes
to `main`. It runs the repository checks and `nx affected` for the Fast and Library suites:
a PR compares against its base, a `main` push against the last successful `main` push, and
without a usable base every Fast and Library test runs. The required `Repository integrity`
job passes only when every other job passed. Drafts and closed PRs run no jobs, and their
skipped gate never reports under the required name, because branch protection counts a
skipped job under that name as passing. GitHub shows a skipped job's `name` expression
unevaluated; evaluated, it would read `Repository integrity (deferred)`. A same-repository
Release Please PR (any `release-please--` branch) runs the
[full validation](../.github/workflows/full-validation.yml) instead of the affected tests:
all Fast and Library tests, the Wholesale system and browser suite, and the NuGet pack plus
PackageSmoke consumer. For a `release-please--` branch, even a fork's,
`Repository integrity` fails unless the full validation passed. Merging it publishes
without running them again; see [release operations](releases.md).

[Nightly validation](../.github/workflows/nightly.yml) runs the same full validation on
`main` every night. To run it on demand, open that workflow in **Actions** and select
**Run workflow**. Its `performance` option also runs all performance suites or just Events,
Messaging or Wholesale, and uploads their reports without a pass/fail threshold.

PostgreSQL-backed Fast projects and the Library suite need a container engine; Wholesale
also needs the browser prerequisites below. The package smoke has its own prerequisites; see
[package candidates and smoke](#package-candidates-and-smoke).

When the pinned SDK is unavailable from your OS package feed, Microsoft's
[SDK installer](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-install-script)
can install the version selected by global.json. Keep SDK selection explicit.

## Native provider and process tests

PostgreSQL and RabbitMQ tests use Testcontainers and require a reachable Docker-compatible
runtime. Rootless Podman can use its user socket through `DOCKER_HOST`.

The fixtures dispose their containers during normal test teardown, including when a test
fails. Keep the Testcontainers [Resource Reaper (Ryuk)](https://dotnet.testcontainers.org/api/resource_reaper/)
enabled so it can remove resources if the test process crashes or is force-killed. Check
shell startup files if test commands inherit `TESTCONTAINERS_RYUK_DISABLED=true`. To
override that export for a single run, prefix the test command with
`TESTCONTAINERS_RYUK_DISABLED=false`. If the container runtime requires disabling Ryuk,
scope the setting to that command and use an environment with independent cleanup for
abandoned test resources.

The repository uses xUnit on Microsoft Testing Platform. Use `dotnet test`
directly for runner-level options.

~~~bash
dotnet test --project tests/Architecture.Tests/Architecture.Tests.csproj --no-progress --no-ansi --output Normal --show-stdout Failed --show-stderr Failed
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj --no-progress --no-ansi --output Normal --show-stdout Failed --show-stderr Failed
~~~

Use the [test map](../tests/README.md) to find family suites and their provider requirements.
If a constrained environment requires serial builds, build separately with -m:1, then run
tests with --no-build. MSBuild arguments are not test-runner arguments.

## Run the reference application

The [sample guide](../samples/Wholesale/README.md), [API setup](../samples/Wholesale/Api/README.md)
and [worker roles](../samples/Wholesale/Worker/README.md) describe explicit initialization,
authentication and credentials. Normal runtime startup does not migrate or seed.

The [AppHost guide](../samples/Wholesale/AppHost/README.md) covers Aspire, OIDC, HTTPS trust
and browser prerequisites. The runtime suite uses actual processes and containers:

~~~bash
dotnet build samples/Wholesale/SystemTests/Wholesale.SystemTests.csproj
pwsh samples/Wholesale/SystemTests/bin/Debug/net10.0/playwright.ps1 install --with-deps chromium
npm run test:wholesale -- --excludeTaskDependencies
~~~

Run local runtime graphs sequentially: container-network teardown can disturb another graph.
The Wholesale test host waits for Aspire cleanup during normal shutdown. On Linux with Podman
selected through `ASPIRE_CONTAINER_RUNTIME=podman` or `DOCKER_HOST` pointing to its Unix socket,
the next Wholesale runtime, browser or performance test recovers abandoned containers and
anonymous volumes from marked test graphs whose owners have exited. Developer AppHost data
stays in its named volume.

Use the AppHost guide's trust instructions for Linux browser and HTTPS tests. To retain
diagnostics locally, create a results directory, set `WHOLESALE_RUNTIME_RESULTS` to its
path, and append `--results-directory="$WHOLESALE_RUNTIME_RESULTS" --report-xunit-trx
--report-xunit-markdown` after `--` on the suite command. This retains AppHost state and
recent logs alongside the Playwright traces and native test reports.

## Package candidates and smoke

The [package guide](../eng/release/README.md) packs candidates with the native SDK. The
[PackageSmoke consumer](../tests/PackageSmoke/README.md) then restores every packed library
from that folder at its committed version, builds with warnings as errors and runs one
PostgreSQL round trip; it needs a disposable PostgreSQL server. Applications consume published
packages from NuGet.org; no custom local-feed service is needed.

For a new consuming application, start with
[modular monolith patterns](../modular-monolith-patterns/README.md).

## Repository checks

The [repository tooling](../eng/repository/README.md) checks verify tooling, the suite
assignment of every test project, workflow action pins, and the local links in the
repository's Markdown; `npm run verify` runs them with the Fast suite. Ignored local notes do
not participate in published documentation. Project files are left to the .NET restore and
build that CI runs: restore fails on a missing solution project, and the build fails on a
missing `Import` or `ProjectReference`. The native .NET checks run from the root:

~~~bash
dotnet csharpier check . --include-generated
dotnet format style Gloaming.slnx --verify-no-changes --no-restore
dotnet format analyzers Gloaming.slnx --verify-no-changes --no-restore
~~~

CSharpier checks all C# from the root, including the PackageSmoke consumer, and
runs in every CI repository check. Formatter upgrades are deliberate: Dependabot ignores
CSharpier, so a version bump lands with its reformat in one PR.

Inspect Nx's MSBuild graph and preview what a change selects with the following commands.

~~~bash
npm run graph
npm run nx -- show projects --affected -t test --base=origin/main
~~~

See the [Nx task graph](../eng/repository/README.md#nx-task-graph-and-test-selection)
for the test inputs and their limits.
