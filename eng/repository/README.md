# Repository tooling

This directory holds the commands that CI and the Git hooks call and the checks of the repository
itself. It requires Node.js 24.21 or newer within the 24.x line; CI uses the exact version in
[`.node-version`](../../.node-version). Install the committed lockfiles with `npm ci`. The root
manifest has no dependency; its lockfile is there for the `npm ci` of the shared CI workflow.
Install the locked tools and run the lightweight integrity checks from any checkout with Docker
running and its Compose plugin installed:

```sh
npm ci --prefix eng/repository --ignore-scripts
npm --prefix eng/repository run check
```

`check` verifies TypeScript types and tooling formatting, runs the tests in this directory and
checks the [local Markdown links](#local-links). The tests check that Release Please's
[changelog exclusions](../../docs/releases.md#changelog-selection) list every family directory
that holds no package, that every container image is [pinned](#container-images), that commitlint
[checks the shape of a breaking footer](#commit-messages), and that the C# example in the
[root README](../../README.md#a-first-outbox) equals the region of the sample program that the build
compiles. The root `npm run verify` runs `check` after the C# formatting check, and
[CI](../../docs/development.md#ci) runs it in the `checks` job.

One command has a script in this directory: [`test-suite.ts`](test-suite.ts)
(`npm run test:app`) runs the Wholesale system suite. With `CI` set it first installs the Aspire
CLI and extracts its bundle to `~/.aspire`, where the `build` job's AppHost build recorded it,
trusts the development certificate and installs Chromium. With `CI_REPORTS_DIR` set it writes test
reports and Wholesale diagnostics there.

The [local link check](#local-links) (`npm --prefix eng/repository run links`) is a service of
[`compose.yaml`](compose.yaml), and `npm run package` has nothing in this directory
([package candidates and smoke](../../docs/development.md#package-candidates-and-smoke)).

## Local commit checks

After installing the repository tooling, install or refresh the Git hooks from the repository root.

```sh
npm exec --offline --prefix eng/repository -- lefthook install
```

The [pre-commit hook](../../lefthook.yml) runs two quick checks, each only when a staged
path matches its pattern:

- CSharpier checks the staged C#, MSBuild, XML and `.config` files.
- `npm --prefix eng/repository run links`, the [local link check](#local-links), runs when a
  Markdown file is staged.

Both read the working tree, so a partially staged file is judged by its working-tree
contents, and a commit that only deletes files runs neither check. The commit-msg hook runs
commitlint with the root [`commitlint.config.mjs`](../../commitlint.config.mjs), as CI does.

Committing runs no build and no test. Run the relevant ones before review, with the
[development commands](../../docs/development.md#build) and the [test map](../../tests/README.md).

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
provider and telemetry, Microsoft.Data.Sqlite, Microsoft.Extensions, ASP.NET Core, Microsoft.Bcl
and System.Security.Cryptography. EF patch releases raise their minimum Microsoft.Extensions
versions, so any of them updated alone would fail restore. The Microsoft Agent Framework and AI
Evaluation packages have the preset's `agent-framework` group.

Where a minor update in a group can require a major of another package in it, as in
`agent-framework`, both arrive in one pull request. The majors of a group whose minors require none
arrive in a second pull request of their own (branch `renovate/major-<group>`), so minor and patch
updates never wait for them. A new .NET major arrives in the `dotnet` major pull request with the
SDK major in `global.json`, because the net11.0 tests run on the runtime the SDK installs.
Renovate changes no target framework or code, so that pull request is where the manual retarget is
added: `TargetFramework` in `Directory.Build.props` and `tests/PackageSmoke/PackageSmoke.csproj`,
the `net11.0` folder in the suite commands (`package.json` and `test-suite.ts`), references that the
new shared framework contains, and the code changes the new majors need. SDK feature-band and patch
updates arrive in their own pull request; Aspire, OpenTelemetry and Testcontainers have their own
groups.

The `xunit.v3.*` packages update together, majors included. `xunit.v3.mtp-v2` depends on exact
versions of `xunit.v3.assert` and `xunit.v3.extensibility.core`, and the shared test support
libraries reference those two directly, so all three central pins must move as one.

Minor and patch updates of the npm packages share one `npm tools` pull request; majors arrive
individually. Renovate also proposes the Node.js version in `.node-version` and the `engines`
ranges, while `@types/node` majors are not proposed: they move with a deliberate Node.js runtime
upgrade. Actions move in one `github-actions` pull request for minor, patch and digest updates,
pinned to full commit SHAs. The shared CI workflow of `oxface/workflows` moves in an
`oxface-workflows` pull request of its own. All these pins need the version comment
(`@<sha> # vX.Y.Z`), because Renovate does not update a bare SHA.

Renovate does not update CSharpier. A formatter version bump reformats sources, so upgrade it
deliberately with the reformat in the same PR.

Renovate does not update `Microsoft.CodeAnalysis.CSharp`, which `Architecture.Tests` reads C# with.
Its version follows the Roslyn that `Microsoft.EntityFrameworkCore.Design` brings, so move it by
hand when an EF Core update fails restore on it.

Renovate does not update the `Microsoft.Data.SqlClient` 7 entry, which shipped packages ask for. It
follows the version that EF Core's SQL Server provider brings, so move it by hand with EF Core. The
rule names the major, so change it there too when the major moves. The entry for tests and samples
is updated.

### Security advisories

Restore fails with `NU1901` (low) to `NU1904` (critical) on a package with a known advisory. It
stops `main` on purpose: nothing else detects a transitive one. Raise a direct package's version;
pin a transitive one in the last group of
[`Directory.Packages.props`](../../Directory.Packages.props), which reaches tests and samples but
not the package smoke: there, raise the direct dependency that brings it. To test a pin, delete it
and run `dotnet restore Gloaming.slnx --force`. If that passes, leave it deleted.

### Container images

One rule covers every container image that the tests and the repository commands start: it keeps
its readable tag with the image index digest, and the runtime pulls the same image even if the tag
moves. Testcontainers builder arguments, the Wholesale AppHosts' `WithPinnedImage` arguments and
the images of the repository commands, in [`compose.yaml`](compose.yaml), are written as
`name:tag@sha256:digest`. The check reads literal arguments and the `image:` lines of Compose files
only; a resource left on Aspire's default image would pass unchecked, so give it a pinned image.
They use one reference per image name. Renovate updates the tag and digest together, in one pull
request for every file that names the image: its docker-compose manager reads `compose.yaml`, and a
custom manager in the shared preset reads each quoted `name:tag@sha256:digest` literal in C#
sources. SQL Server majors are not proposed: 2022 is the
oldest version Gloaming supports. The Testcontainers package pins its own Ryuk image by digest. To
move an image by hand, choose the tag, take the `Digest` line from the following command, and
replace the tag and digest together in every file that names the image:

```sh
docker buildx imagetools inspect postgres:18.6
```

Library project declarations describe the packages their code uses. Review a bot-added
PackageReference against that contract rather than widening architecture assertions to accept
it automatically. Restore, architecture tests and the package-only smoke consumer verify the
resulting graph.

## Local links

`npm --prefix eng/repository run links` checks the local links in the repository's Markdown
with [lychee](https://github.com/lycheeverse/lychee), which `docker compose` runs from its pinned
image. It reads each Markdown file in the working tree, hidden folders included, that no
`.gitignore` or `.ignore` file excludes, tracked or not. It does not see a user's global Git ignore
file, nor, in a linked worktree, `.git/info/exclude`. The settings are in the root
[`lychee.toml`](../../lychee.toml). Each inline link, image and
reference definition with a local destination must name a file or directory that exists, and a
link to a heading (`file.md#section` or `#section`) must name a heading of that Markdown file.
Code and HTML comments are not read as links. A link to a file on this repository's `main` on
GitHub, as the [modular monolith patterns](../../modular-monolith-patterns/README.md) use, is
checked against the working tree in the same way. Links to other sites are not checked. Each broken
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
limit, and its other rules remain enabled. One rule of the repository's own checks the shape of a
breaking footer, which the release notes print as one line. CI and the commit hook use the same
configuration; dependency bots receive no validation bypass.

Which type to use and what a breaking entry says are review rules in the
[repository workflow](../../docs/conventions/repository.md#commit-messages).

The CI `checks` job lints a pull request's commits and its title, which becomes the subject on
`main` when a multi-commit PR is squash-merged; [CI](../../docs/development.md#ci) says when to rerun
it.
