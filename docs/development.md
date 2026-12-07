# Development and verification

Library packages, contracts and adoption tests live under src/Gloaming.{Family}/.
[Wholesale](../samples/Wholesale/README.md) is the reference application, with Access, Sales
and Inventory plus native API, worker, migration/setup and Aspire composition.

## Build

Use the .NET SDK selected by global.json and Node selected by the tooling package manifests.
The SDK uses `patch` roll-forward: prefer the specified version, or use a later installed
patch in the same feature band when that version is absent. CI installs the specified SDK
instead of resolving a moving latest-patch channel. Update the version in global.json to
change the SDK installed by CI.

Restore the pinned tools and dependencies:

~~~bash
dotnet tool restore
npm ci --ignore-scripts
npm ci --prefix eng/repository
npm ci --prefix eng/release
npm ci --prefix modular-monolith-patterns
dotnet restore Gloaming.slnx
npm exec --offline --prefix eng/repository -- lefthook install
~~~

The last command installs the Git hooks that check staged changes before each commit; see
[local commit checks](../eng/repository/README.md#local-commit-checks).

Run the day-to-day commands from the repository root.

| Task | Command |
| --- | --- |
| Build the full solution | `dotnet build Gloaming.slnx --no-restore` |
| Test projects affected by your changes | `npm run test:affected` |
| Run the fast native baseline without provider services | `npm run test:fast` |
| Run all regular .NET tests, including architecture and Wholesale runtime | `npm test` |
| Run selected .NET test projects | `npm test -- -p InboxPostgresTests,OutboxPostgresTests` |
| Run ordinary .NET tests without architecture and Wholesale runtime | `npm run test:ordinary` |
| Run native suites and tooling checks | `npm run verify` |
| Run the opt-in performance suites | `npm run perf` |
| Start Wholesale with the configured AppHost | `aspire start` |

Run `npm test` or `npm run perf` from a capability directory such as
`src/Gloaming.Messaging` or `samples/Wholesale` to select its subtree. Explicit
`-p` project names work from either location. Use
`npm run nx -- show projects -t test-dotnet` or
`npm run nx -- show projects -t performance` to list selectable projects.

On ordinary ready PRs and pushes to `main`, [Validate pull requests and main](../.github/workflows/ci.yml)
runs repository checks and selects affected
native tests, package smoke, and a Wholesale host smoke as applicable. Non-Markdown changes
outside the mapped source roots, such as workflows, tool manifests and shared build files,
use the fast baseline unless a scoped .NET change selects affected tests. A verified NuGet
version bump with only release metadata changes also uses the fast baseline, plus
package smoke and release-tool checks. Other edits to the shared build properties or
mixed changes still use normal affected selection. CI uses the verifier from the
comparison base, and cannot narrow the checks if that base has no verifier. The required
`Repository integrity` job checks the results of these jobs; it does not run the suites itself.
The same-repository Release Please PR into `main` is the exception: it selects the full native
and Wholesale runtime/browser suites and the NuGet package consumer and Kafka proofs before
merge. Merging it publishes without running them again. See [release operations](releases.md).

[Full validation (nightly and manual)](../.github/workflows/extended-validation.yml) runs all
ordinary native projects and the full Wholesale system and browser suite nightly on `main`.
To run it on demand, open that workflow in **Actions** and select **Run workflow**. It also offers a `performance`
option for all performance targets or just Events, Messaging, or Wholesale. Package
adoption, including Kafka, is a release PR check, not part of the nightly sweep.
The [test guide](../tests/README.md#run-one-suite) shows the individual suite
commands, execution order and report locations.

The full native sweep needs a container engine and the Wholesale browser prerequisites
below. Package-candidate verification has its own
[PostgreSQL connection](../eng/release/README.md#full-package-adoption-proof).
The [package guide](../eng/release/README.md) shows how to pack candidates and pass their
folder/version explicitly to either proof.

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
dotnet test --project tests/ArchitectureTests/ArchitectureTests.csproj --no-progress --no-ansi --output Normal --show-stdout Failed --show-stderr Failed
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj --no-progress --no-ansi --output Normal --show-stdout Failed --show-stderr Failed
~~~

Use the [test map](../tests/README.md) to find family suites and their provider requirements.
If a constrained environment requires serial builds, build separately with -m:1, then run
tests with --no-build. MSBuild arguments are not test-runner arguments.

## Native Kafka package proof

The separate [Kafka recipe](../modular-monolith-patterns/kafka.md) uses the pinned SDK and
Node with Testcontainers. First pack candidates using the native SDK as described in the
[package guide](../eng/release/README.md#prepare-package-candidates). The proof builds an
external consumer from that folder with a fresh cache, then runs disposable Kafka/PostgreSQL.

~~~bash
npm run verify:kafka -- --feed .artifacts/packages --version 0.1.0
~~~

Use the Docker-compatible socket for your engine. The [Kafka consumer guide](../eng/release/consumers/Kafka/README.md)
includes the rootless Podman invocation, retained evidence and resource ownership. Native provider/process, ordinary
package and this Kafka package profile protect different integration obligations.

## Run the reference application

The [sample guide](../samples/Wholesale/README.md), [API setup](../samples/Wholesale/Api/README.md)
and [worker roles](../samples/Wholesale/Worker/README.md) describe explicit initialization,
authentication and credentials. Normal runtime startup does not migrate or seed.

The [AppHost guide](../samples/Wholesale/AppHost/README.md) covers Aspire, OIDC, HTTPS trust
and browser prerequisites. The runtime suite uses actual processes and containers:

~~~bash
dotnet build samples/Wholesale/RuntimeComposition.Tests/RuntimeComposition.Tests.csproj
pwsh samples/Wholesale/RuntimeComposition.Tests/bin/Debug/net10.0/playwright.ps1 install --with-deps chromium
npm run test:system -- --excludeTaskDependencies
npm run test:browser -- --excludeTaskDependencies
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
--report-xunit-markdown` after `--` on either suite command. This retains AppHost state and
recent logs alongside the Playwright traces and native test reports.

## Prepare package candidates

~~~bash
dotnet pack @eng/release/pack.rsp --output .artifacts/packages
~~~

The native SDK selects library projects through IsPackable. Use the candidate folder and
committed version with the [package proofs](../eng/release/README.md#full-package-adoption-proof).
Applications consume published packages from NuGet.org; no custom local-feed service is needed.

For a new consuming application, start with
[modular monolith patterns](../modular-monolith-patterns/README.md).

## Repository checks

~~~bash
npm --prefix eng/repository run check
npm --prefix eng/release run check
dotnet csharpier check . --include-generated
dotnet format style Gloaming.slnx --verify-no-changes --no-restore
dotnet format analyzers Gloaming.slnx --verify-no-changes --no-restore
~~~

[Repository tooling](../eng/README.md) checks public Markdown and literal
project/source links. Ignored local notes do not participate in published documentation.
CSharpier checks all C# from the root, including the retained package-consumer sources, and
runs in every CI repository check. Formatter upgrades are deliberate: Dependabot ignores
CSharpier, so a version bump lands with its reformat in one PR. The [native proxy suite](../eng/release/tests/KafkaProxy.Tests.csproj)
exercises socket lifecycles as part of the ordinary Nx tests.

The [CI workflow](../.github/workflows/ci.yml) reports the comparison range and selected checks.
Inspect Nx's MSBuild graph and verify affected selection locally with the following commands.

~~~bash
npm run graph
npm run check:nx
~~~

See the [Nx and CI selection rules](../eng/repository/README.md#nx-task-graph-and-ci-selection)
for the environment scopes, comparison SHAs, linked fixture inputs and limits.
