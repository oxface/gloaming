# Repository tooling

Requires Node.js 24.21 or newer within the 24.x line; CI uses the exact version in
[`.node-version`](../../.node-version). Install the committed lockfiles with `npm ci`.
Install the locked tools, the root Nx install that the suite test needs, and run the
lightweight integrity checks from any checkout with Docker running:

```sh
npm ci --ignore-scripts
npm ci --prefix eng/repository --ignore-scripts
npm --prefix eng/repository run check
```

`check` verifies TypeScript types and tooling formatting, runs the tests in this directory and
checks the [local Markdown links](#local-links). The tests check that every test project in
`Gloaming.slnx` is an Nx project with a `test` target that matches exactly one suite name
pattern, suite and namespace names,
that a Fast suite declares each xUnit fixture type once, that Release Please's
[changelog exclusions](../../docs/releases.md#changelog-selection) list every family directory
that holds no package, that every container image is [pinned](#container-images), and the
package set that [`package.ts`](package.ts) accepts. The root `npm run verify` runs `check` after
the .NET formatting, style and analyzer checks; CI runs it in the `checks` job of every
validated run ([CI](../../docs/development.md#ci)).

The root commands that CI calls are scripts in this directory:

- [`test-suite.ts`](test-suite.ts) (`npm test`, `npm run test:integration`, `npm run test:app`)
  runs one suite with Nx: the suite's projects that Nx finds affected between `NX_BASE` and
  `NX_HEAD` (default `HEAD`) when `NX_BASE` is set, otherwise all of them. With `CI` set it runs
  the existing build (`--excludeTaskDependencies`), three test tasks at a time, and for the
  Wholesale suite first installs the Aspire CLI and extracts its bundle to `~/.aspire`, where the
  `build` job's AppHost build recorded it, trusts the development certificate and installs
  Chromium. With `CI_REPORTS_DIR` set it writes test reports and Wholesale diagnostics there.
- [`package.ts`](package.ts) (`npm run package`) packs into `.artifacts/packages`, requires
  exactly each `src/Gloaming.<Family>/Gloaming.<Package>` package and its symbols at the
  committed version (and the release's version when `CI_RELEASE_VERSION` is set), runs the
  [PackageSmoke consumer](../../tests/PackageSmoke/README.md) against a PostgreSQL container,
  and copies the archives to `CI_PACKAGES_DIR` when that is set.
- [`links.ts`](links.ts) (`npm --prefix eng/repository run links`) is the
  [local link check](#local-links).

## Local commit checks

After installing the repository tooling, install or refresh the Git hooks from the repository root.

```sh
npm exec --offline --prefix eng/repository -- lefthook install
```

The [pre-commit hook](../../lefthook.yml) runs two quick checks, each only when a staged
path matches its pattern:

- CSharpier checks the staged C#, MSBuild, XML and `.config` files.
- `node eng/repository/links.ts`, the [local link check](#local-links), runs from the
  repository root when a Markdown file is staged.

Both read the working tree, so a partially staged file is judged by its working-tree
contents, and a commit that only deletes files runs neither check. The commit-msg hook runs
commitlint with the root [`commitlint.config.mjs`](../../commitlint.config.mjs), as CI does. CI
runs the exact checks on every ready PR.

Native tests, full-solution style/analyzer verification and package adoption run in CI.
Run relevant checks before review using the
[development commands](../../docs/development.md#repository-checks) and
[test map](../../tests/README.md); committing does not execute those suites.

## Dependency updates

Renovate proposes dependency updates and the maintainer merges every one of them; nothing merges
automatically. [`.github/renovate.json`](../../.github/renovate.json) extends the shared
[oxface preset](https://github.com/oxface/workflows/blob/main/docs/renovate.md), which sets the
policy: latest stable versions, new branches on Mondays, a release age of 7 days (30 for majors,
actions and reusable workflows, none for `oxface/workflows`), three open pull requests at a time
and `chore(deps):` commit messages. Updates that wait are listed in Renovate's Dependency
Dashboard issue. Security fixes come from the repository's Dependabot alerts, which stay on;
Renovate opens them at once. Dependabot opens no version updates.

The .NET release train moves in one `dotnet` group: EF Core, `dotnet-ef`, the Npgsql driver,
provider and telemetry, Microsoft.Data.Sqlite, Microsoft.Extensions, ASP.NET Core and
Microsoft.Bcl, together with the Microsoft Agent Framework and AI Evaluation packages, which this
repository adds to the group. EF patch releases raise their minimum Microsoft.Extensions versions,
and an Agent Framework or AI Evaluation release can raise the Microsoft.Extensions major
(Workflows 1.29.0 needs 11.0), so any of them updated alone would fail restore. Agent Framework
packages also cannot raise Workflows' Agents dependency above a consumer's central pin this way.

A group's majors arrive in a second pull request of their own (branch `renovate/major-<group>`),
so minor and patch updates never wait for them. The Agent Framework and AI Evaluation packages are
the exception: their majors arrive in the `dotnet` pull request itself, because an Agent Framework
minor can require an AI Evaluation major. A new .NET major arrives in the `dotnet` major pull
request with the SDK major in `global.json`, because the net11.0 tests run on the runtime the SDK
installs. Renovate changes no target framework or code, so that pull request is where the manual
retarget is added: `TargetFramework` in `Directory.Build.props` and
`tests/PackageSmoke/PackageSmoke.csproj`, references that the new shared framework contains, and
the code changes the new majors need. SDK feature-band and patch updates arrive in their own pull
request; Aspire, OpenTelemetry and Testcontainers have their own groups.

The `xunit.v3.*` packages update together, majors included. `xunit.v3.mtp-v2` depends on exact
versions of `xunit.v3.assert` and `xunit.v3.extensibility.core`, and the shared test support
libraries reference those two directly, so all three central pins must move as one.

Nx packages update together. Minor and patch updates of the other npm packages, in the root
manifest and the repository tool package, share one `npm tools` pull request; majors arrive
individually. Renovate also proposes the Node.js version in `.node-version` and the `engines`
ranges, while `@types/node` majors are not proposed: they move with a deliberate Node.js runtime
upgrade. Actions move in one `github-actions` pull request for minor, patch and digest updates,
pinned to full commit SHAs. The shared workflows and the publish action of `oxface/workflows` move
together in an `oxface-workflows` pull request. Their pins need the version comment
(`@<sha> # vX.Y.Z`), because Renovate does not update a bare SHA.

Renovate does not update CSharpier. A formatter version bump reformats sources, so upgrade it
deliberately with the reformat in the same PR. CI checks
C# formatting once, from the repository root, on every run.

### Security advisories

Restore fails with `NU1901` (low) to `NU1904` (critical) on a package with a known advisory. It
stops `main` on purpose: nothing else detects a transitive one. Raise a direct package's version;
pin a transitive one in the last group of [`Directory.Packages.props`](../../Directory.Packages.props),
which reaches tests and samples but not the package smoke. To test a pin, delete it and run
`dotnet restore Gloaming.slnx --force`. If that passes, leave it deleted.

### Container images

One rule covers every container image that the tests and the repository commands start: it
keeps its readable tag with the image index digest, and the runtime pulls the same image even if
the tag moves. Testcontainers builder arguments and the images of the repository commands, in
[`images.ts`](images.ts), are written as `name:tag@sha256:digest`; an Aspire resource that sets
`WithImageTag` follows it with `WithImageSHA256`. The check reads literal arguments only; a
resource left on Aspire's default image would pass unchecked, so set its tag. They use one
reference per image name. Renovate updates them: a custom manager in `.github/renovate.json`
reads each quoted `name:tag@sha256:digest` literal in C# sources and in `images.ts`, so one pull
request moves the tag and digest in every file that names the image. Aspire digests are updated
by hand. The Testcontainers package pins its own Ryuk image by digest. To move an image by hand,
choose the tag, take the `Digest` line from the following command, and replace the tag and digest
together in every file that names the image:

```sh
docker buildx imagetools inspect postgres:18.6
```

Library project declarations describe the packages their code uses. Review a bot-added
PackageReference against that contract rather than widening architecture assertions to accept
it automatically. Restore, architecture tests and the package-only smoke consumer verify the
resulting graph.

## Local links

`npm --prefix eng/repository run links` checks the local links in the repository's Markdown
with [lychee](https://github.com/lycheeverse/lychee), run from its pinned image on Docker. It
reads each Markdown file that Git tracks or does not ignore, as the working tree holds it, and
the settings in the root [`lychee.toml`](../../lychee.toml). Each inline link, image and
reference definition with a local destination must name a file or directory that exists, and a
link to a heading (`file.md#section` or `#section`) must name a heading of that Markdown file.
Code and HTML comments are not read as links. Links to other sites are not checked. Each broken
link is reported with its file, line and column, and the command then exits unsuccessfully.

The check keeps documentation working; it is not a security boundary, because a pull request
runs its own copy of this tooling. A link to an ignored path, such as build output or
`node_modules`, passes when that path exists in the working tree. Project files are left to
the .NET build:
restore fails on a missing solution project, the build fails on a missing `Import`, and the root
[build properties](../../Directory.Build.props) make MSBuild's warning for a missing
`ProjectReference` (MSB9008) an error.

## Commit messages

Commitlint uses the root [`commitlint.config.mjs`](../../commitlint.config.mjs) and
Conventional Commits: a recognized lowercase type, optional scope and nonempty subject. Subject
capitalization and header length are unrestricted, so both `chore: bump dependencies` and
`chore: Bump dependencies` pass, as do dependency-update titles that name several packages,
paths and a group. Body and footer lines keep `@commitlint/config-conventional`'s 100-character
limit, and its other rules remain enabled. CI and the commit hook use the same configuration;
dependency bots receive no validation bypass.

Which type to use and what a breaking entry says are review rules in the
[repository workflow](../../docs/conventions/repository.md#commit-messages).

The CI `checks` job lints a pull request's commits, or the commits of a push to `main`, with
[`commitlint-github-action`](https://github.com/wagoid/commitlint-github-action), and a pull
request's title with
[`action-semantic-pull-request`](https://github.com/amannn/action-semantic-pull-request), which
reads the current title, so rerunning the job after a retitle checks the new one. The title
becomes the subject on `main` when a multi-commit PR is squash-merged. Changing a title starts no
run, so rerun `checks` after changing one that had passed. A `main` push lints its commits again,
which is the only check of a subject edited in the merge dialog.

## Nx task graph and test selection

The root [Nx configuration](../../nx.json) pins the first-party `@nx/dotnet` plugin
through the root [manifest](../../package.json) and lockfile. MSBuild infers project
references, build dependencies and each test project's `test` target. The
[repository tooling](project.json) exposes only its `check` script to Nx, so no npm `test`
script joins the .NET suites.

Install and restore before using the inferred graph:

```bash
npm ci --ignore-scripts
dotnet restore Gloaming.slnx
npm run nx -- show projects -t test
npm run graph
npm run nx -- run repository-tools:check
```

Suites are selected by project name: Fast `*.Tests`, Library `*.IntegrationTests` and Wholesale
`*.SystemTests` (see the [test guide](../../tests/README.md#suites)). On an ordinary pull
request CI runs the projects that Nx finds affected ([CI](../../docs/development.md#ci)); a
push to `main` and a Release Please pull request run all of them. Nx builds a test project and
the projects it references before running it, except in CI, where the `build` job built
everything once. Architecture.Tests
references every shipping package and reads every project file in place from the checkout, so
its [project configuration](../../tests/Architecture.Tests/project.json) makes it depend on every
project. Projects do not link files from other projects; a data fixture belongs to one project
and reaches its consumers as that project's copied content.

Tests always execute freshly (`cache: false`); inferred build outputs may be reused from
the local `.nx` cache. Nx runs up to two tasks concurrently by default; CI runs three test
tasks at a time.
Nx Cloud connections are disabled and no remote cache or distributed execution is configured.
See the [development guide](../../docs/development.md#build) for the commands and the
[test guide](../../tests/README.md#reports) for report locations.
