# Development and verification

## Repository layout

New and moved files follow this layout; some older ones predate it.

- Each family has one folder. What proves one family lives in that folder, and what crosses families
  lives at the root.
- A package's folder, project and root namespace have the package ID as their name. The folder is
  flat; only an [`*Authoring` namespace](conventions/library-design.md#authoring-namespaces) gets a
  subfolder.

~~~text
src/Gloaming.<Family>/
  README.md                      what the family is and which package to choose
  docs/<topic>.md                guides that span packages
  Gloaming.<Id>/                 one package; its README.md has the ID as its title
  samples/<Name>/                namespaces that start with Gloaming.Samples
  tests/<Suite>/                 one project for each suite
  tests/Behaviour[/<Area>]/      shared tests that each database's suite derives
  tests/TestSupport/             helpers, no tests
  tests/Fixtures/<Name>/         small consumer programs that tests use
samples/<Application>/           applications that combine families
tests/<Suite>/                   suites that cross families, and the package smoke
tests/Support/<Name>/            database, broker and process support for every suite
~~~

The [test strategy](../tests/STRATEGY.md#one-suite-per-package-and-database) says how suites are
named, and the [test guide](../tests/README.md#test-rules) what their helpers and fixtures hold.
[Wholesale](../samples/Wholesale/README.md) is the reference application, with Access, Sales and
Inventory plus native API, worker, migration/setup and Aspire composition.

## Build

Use the .NET SDK selected by global.json and Node selected by the tooling package manifests.
The SDK uses `patch` roll-forward: prefer the specified version, or use a later installed
patch in the same feature band when that version is absent. CI installs the specified SDK
instead of resolving a moving latest-patch channel. Update the version in global.json to
change the SDK installed by CI. The SDK major matches the libraries' target framework: the
net11.0 tests run on the runtime that the .NET 11 SDK installs, so a new SDK major comes with
the retarget. Renovate proposes the .NET release-train packages (Microsoft.Extensions, ASP.NET
Core, EF Core, Npgsql and `dotnet-ef`) in one group. Their majors arrive in a separate pull
request with the SDK major. Renovate changes no target framework or code, so that pull request is
where the manual retarget is added: the target framework, references that the new shared
framework contains, and the code fixes ([dependency
updates](../eng/repository/README.md#dependency-updates)).

The root [NuGet configuration](../nuget.config) clears the package sources that a machine's own
NuGet configuration adds and restores every solution package from NuGet.org, so an extra or
unreachable feed there neither supplies a package nor breaks restore. Packages already in the
global packages folder are reused whichever feed supplied them.

Restore the pinned tools and dependencies:

~~~bash
dotnet tool restore
npm ci --ignore-scripts
npm ci --prefix eng/repository --ignore-scripts
dotnet restore Gloaming.slnx
npm exec --offline --prefix eng/repository -- lefthook install
~~~

The last command installs the Git hooks that run before each commit. Staged paths select the
checks, which then read the working-tree contents, not the staged snapshot; see
[local commit checks](../eng/repository/README.md#local-commit-checks). Orca runs these commands
when it prepares a new workspace, from [`orca.yaml`](../orca.yaml).

Run the day-to-day commands from the repository root. Test projects belong to a suite by
[name](../tests/STRATEGY.md#suite-suffixes).

| Task | Command |
| --- | --- |
| Build the full solution | `npm run build` |
| Run the Fast suite (`*.Tests`) | `npm test` |
| Run the Library suite (`*.IntegrationTests`) | `npm run test:integration` |
| Run the Wholesale system and browser suite | `npm run test:app` |
| Run selected test projects | `npm run nx -- run-many -t test -p MessagingInboxPostgres.IntegrationTests` |
| Pack the libraries and run the package smoke | `npm run package` |
| Run the formatting and tooling checks | `npm run verify` |
| Start Wholesale with the configured AppHost | `DOTNET_ENVIRONMENT=Development aspire start` |

`npm run nx -- show projects -t test` lists the selectable projects. Outside CI, Nx builds a
selected project's dependencies before its tests. Set `NX_BASE` to a commit, for example
`NX_BASE=origin/main npm test`, to run only the projects that Nx finds affected by the commits
since it, as CI does on a pull request.

PostgreSQL-backed Fast projects and the Library suite need Docker Engine; Wholesale
also needs the browser prerequisites below. The link check runs its container on Docker too.

When the pinned SDK is unavailable from your OS package feed, Microsoft's
[SDK installer](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-install-script)
can install the version selected by global.json. Keep SDK selection explicit.

## CI

[CI](../.github/workflows/ci.yml) calls the shared validation workflow of
[`oxface/workflows`](https://github.com/oxface/workflows/blob/main/docs/adoption.md), pinned to the
commit of a release, which runs the repository commands above. It runs on pull requests that are
ready for review and on every push to `main`. A draft runs nothing: its run reports one skipped
`ci` check, never the required check, so a pull request's head has no result until it is ready.
GitHub reads the required check from the newest run of the head and shows "Expected — Waiting
for status to be reported" until that run's last job, `required`, starts. Editing a pull request
starts no run: after correcting a title that failed `checks`, rerun the failed jobs, which read
the current title. A newer push to a pull request cancels its older run; runs of `main` pushes
are never cancelled, so every merge gets a result of its own.

| Job | Runs | Checks |
| --- | --- | --- |
| `checks` | `npm run verify` | The pull request title ([`action-semantic-pull-request`](https://github.com/amannn/action-semantic-pull-request)) and the commit messages ([`commitlint-github-action`](https://github.com/wagoid/commitlint-github-action), with [`commitlint.config.mjs`](../commitlint.config.mjs)), then C# formatting and the [repository tooling check](../eng/repository/README.md) |
| `build` | `npm run build` | Restores and builds `Gloaming.slnx` once, with code style and analyzers enforced and warnings as errors. The test jobs restore its outputs and do not build |
| `test` | `npm test` | The Fast suite |
| `integration` | `npm run test:integration` | The Library suite |
| `app` | `npm run test:app` | The Wholesale system and browser suite, after installing the Aspire CLI and its bundle, trusting the development certificate and installing Chromium |
| `package` | `npm run package` | Packs every library and builds the [PackageSmoke consumer](../tests/PackageSmoke/README.md) from those archives |
| `required` | | Passes only when every other job passed. The `main` ruleset requires this check, reported as `ci / required` |

On an ordinary pull request, each test command runs the projects of its suite that Nx finds
affected between the pull request's base and the commit under test. Nx counts
`Directory.Build.props`, `Directory.Packages.props` and `global.json` as inputs of every
project, and [Architecture.Tests](../tests/Architecture.Tests/project.json) depends on every
project because it reads their project files. A test that reads another project's files without
referencing that project is not selected by a change to them.

The test strategy says [which runs test every project](../tests/STRATEGY.md#when-they-run) and why
there is no nightly run. A Release Please pull request is one from a `release-please--` branch, and
its run is the release validation ([release operations](releases.md)). Test reports and Wholesale
diagnostics are kept as run artifacts for 7 days ([test reports](../tests/README.md#reports)).

Actions are pinned to a full commit SHA; the repository's Actions settings require it.

## Native provider and process tests

PostgreSQL, SQL Server and RabbitMQ tests use Testcontainers and require a reachable
Docker Engine; the SQLite suites need none. Docker is the only supported container runtime.

The fixtures dispose their containers during normal test teardown, including when a test
fails. Keep the Testcontainers [Resource Reaper (Ryuk)](https://dotnet.testcontainers.org/api/resource_reaper/)
enabled so it can remove resources if the test process crashes or is force-killed. Check
shell startup files if test commands inherit `TESTCONTAINERS_RYUK_DISABLED=true`. To
override that export for a single run, prefix the test command with
`TESTCONTAINERS_RYUK_DISABLED=false`.

The repository uses xUnit on Microsoft Testing Platform. Use `dotnet test`
directly for runner-level options.

~~~bash
dotnet test --project tests/Architecture.Tests/Architecture.Tests.csproj --no-progress --no-ansi --output Normal --show-stdout Failed --show-stderr Failed
dotnet test --project samples/Wholesale/Tests/Wholesale.Tests.csproj --no-progress --no-ansi --output Normal --show-stdout Failed --show-stderr Failed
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
npm run build
pwsh samples/Wholesale/SystemTests/bin/Debug/net11.0/playwright.ps1 install --with-deps chromium
npm run test:app
~~~

Run local runtime graphs sequentially: container-network teardown can disturb another graph.
The Wholesale test host waits for Aspire cleanup during normal shutdown. Developer AppHost data
stays in its named volume.

Use the AppHost guide's trust instructions for Linux browser and HTTPS tests. To retain
diagnostics locally, set `CI_REPORTS_DIR` to a directory: the suite writes its native test
reports to `system/` there and keeps AppHost state and recent logs beside the Playwright traces.

## Package candidates and smoke

`npm run package` empties `.artifacts/packages` and runs two SDK commands:

~~~bash
dotnet pack Gloaming.slnx --output .artifacts/packages
dotnet build tests/PackageSmoke --no-incremental
~~~

The first writes a `.nupkg` and a `.snupkg` for every library, in the Release configuration that
`dotnet pack` uses by default. The second builds the
[PackageSmoke consumer](../tests/PackageSmoke/README.md), which restores every library from those
archives only and compiles against them; `--no-incremental` makes it compile even when an earlier
build looks up to date. It fails when a package is missing or has another version. Nothing checks
that each `.snupkg` exists or that no other package was packed.

`npm run package` needs a POSIX shell; on Windows, delete `.artifacts/packages` and run the two
commands instead.

With `CI_PACKAGES_DIR` set, the archives are then copied to that directory, which is where the shared
CI workflow uploads them from. The [release workflow](../.github/workflows/release.yml) calls the two
commands directly and passes the smoke the version of its tag, with
`-p:GloamingPackageVersion=VERSION`.

Projects are not packable by default ([`Directory.Build.props`](../Directory.Build.props)).
[`src/Directory.Build.props`](../src/Directory.Build.props) opts in each project under `src/`
whose name starts with `Gloaming.` and sets the shared package metadata and symbols. A library
added to the solution as `src/Gloaming.<Family>/Gloaming.<Package>/Gloaming.<Package>.csproj` is
packed with the others, and the smoke requires it. Its project file sets the package's own
`Description` and `PackageTags`; the build fails without them. `VersionPrefix` in
[`src/Version.props`](../src/Version.props) is the version of every package. Packaged README links
point to the release tag, `gloaming-v<VersionPrefix>`; set `GloamingReadmeRef` to use another Git
ref.

A local pack can hold uncommitted changes and certifies no release. Applications consume
published packages from NuGet.org; no custom local-feed service is needed.

For a new consuming application, start with
[modular monolith patterns](../modular-monolith-patterns/README.md).

## Repository checks

`npm run verify` runs the checks of the CI `checks` job except the title and commit-message
lints: C# formatting, then the
[repository tooling check](../eng/repository/README.md) of tooling, the suite assignment of
every test project, image pins and the local links in the repository's Markdown. Ignored local
notes do not participate in published documentation. Project files are left to the .NET
restore and build: restore fails on a missing solution project, and the build fails on a
missing `Import` or `ProjectReference`. Code style and analyzers are the build's: `npm run build`
fails on them.

CSharpier checks all C# from the root, including the PackageSmoke consumer. Formatter upgrades
are deliberate: Renovate does not update CSharpier, so a version bump lands with its reformat in
one PR.

Inspect Nx's MSBuild graph with `npm run graph`. See the
[Nx task graph](../eng/repository/README.md#nx-task-graph-and-test-selection) for how Nx runs
the suites.
