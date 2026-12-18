# Repository tooling

Requires Node.js 24.21 or newer within the 24.x line; CI uses the exact version in
[`.node-version`](../../.node-version). Install the committed lockfiles with `npm ci`.
Install the locked tools and run the lightweight integrity checks from any checkout:

```sh
npm ci --prefix eng/repository --ignore-scripts
npm --prefix eng/repository run check
```

`check` verifies TypeScript types, tooling formatting, [local Markdown links](#local-references), that every
third-party action in a workflow is pinned to a full commit SHA, that every workflow and test
container image is pinned as `name:tag@sha256:digest`, the release workflow's tag selection,
registry publication and announcement, that the tests job runs every Fast and Library test
without a comparison base, that validated runs and releases smoke-test the NuGet archives
they pack, that `Repository integrity` requires the Wholesale system tests for
every Release Please PR, that the NuGet pack accepts exactly the shipping
packages and their symbols, and the pull-request [title check](#commit-messages).
It also checks that every test project in `Gloaming.slnx` is an Nx project with a `test`
target that matches exactly one suite name pattern; that case needs the root Nx install
(`npm ci --ignore-scripts`) and is skipped outside CI when it is missing. It checks suite and
namespace names, that a Fast suite declares each xUnit fixture type once, and that Release
Please's [changelog exclusions](../../docs/releases.md#changelog-selection) list every family
directory that holds no package. `Repository integrity` includes the check, including for
documentation-only PRs. The release cases run [`release.sh`](../release/release.sh) and the
inline shell of the NuGet pack and publishing steps with Bash and coreutils against stub `gh`
and `dotnet` commands; they do not publish, reach a registry or execute GitHub's
expression engine. The `Repository integrity` case evaluates its job conditions with a small
stand-in that covers only the syntax those conditions use.

## Local commit checks

After installing the repository tooling, install or refresh the Git hooks from the repository root.

```sh
npm exec --offline --prefix eng/repository -- lefthook install
```

The [pre-commit hook](../../lefthook.yml) runs two quick checks, each only when a staged
path matches its pattern:

- CSharpier checks the staged C#, MSBuild, XML and `.config` files.
- `node eng/repository/check-references.ts`, the [local reference check](#local-references),
  runs from the repository root when a Markdown file is staged.

Both read the working tree, so a partially staged file is judged by its working-tree
contents, and a commit that only deletes files runs neither check. CI runs the exact checks on
every ready PR. Commit-message validation runs separately through commitlint. These checks
require the pinned Node/SDK and restored tools, with no database or broker needed.

Native tests, full-solution style/analyzer verification and package adoption run in CI.
Run relevant checks before review using the
[development commands](../../docs/development.md#repository-checks) and
[test map](../../tests/README.md); committing does not execute those suites.

## Dependency updates

Renovate proposes dependency updates and the maintainer merges every one of them; nothing merges
automatically. [`.github/renovate.json`](../../.github/renovate.json) extends the shared
[oxface preset](https://github.com/oxface/workflows/blob/main/docs/renovate.md), which sets the
policy: latest stable versions, new branches on Mondays, a release age of 7 days (30 for majors,
actions and reusable workflows), three open pull requests at a time and `chore(deps):` commit
messages. Updates that wait are listed in Renovate's Dependency Dashboard issue. Security fixes
come from the repository's Dependabot alerts, which stay on; Renovate opens them at once.
Dependabot opens no version updates.

The .NET release train moves in one `dotnet` group: EF Core, `dotnet-ef`, the Npgsql driver,
provider and telemetry, Microsoft.Extensions, ASP.NET Core and Microsoft.Bcl, together with the
Microsoft Agent Framework and AI Evaluation packages, which this repository adds to the group.
EF patch releases raise their minimum Microsoft.Extensions versions, and an Agent Framework or AI
Evaluation release can raise the Microsoft.Extensions major (Workflows 1.29.0 needs 11.0), so
any of them updated alone would fail restore. Agent Framework packages also cannot raise
Workflows' Agents dependency above a consumer's central pin this way.

A group's majors arrive in a second pull request of their own (branch `renovate/major-<group>`),
so minor and patch updates never wait for them. A new .NET major arrives in the `dotnet` major
pull request with the SDK major in `global.json`, because the net11.0 tests run on the runtime
the SDK installs. Renovate changes no target framework or code, so that pull request is where
the manual retarget is added: `TargetFramework` in `Directory.Build.props` and
`tests/PackageSmoke/PackageSmoke.csproj`, references that the new shared framework contains, and
the code changes the new majors need. SDK feature-band and patch updates arrive in their own
pull request; Aspire, OpenTelemetry and Testcontainers have their own groups.

The `xunit.v3.*` packages update together, majors included. `xunit.v3.mtp-v2` depends on exact
versions of `xunit.v3.assert` and `xunit.v3.extensibility.core`, and the shared test support
libraries reference those two directly, so all three central pins must move as one.

Nx packages update together. Minor and patch updates of the other npm packages, in the root
manifest and the repository tool package, share one `npm tools` pull request; majors arrive
individually. Renovate also proposes the Node.js version in `.node-version` and the `engines`
ranges, while `@types/node` majors are not proposed: they move with a deliberate Node.js runtime
upgrade. Actions move in one `github-actions` pull request for minor, patch and digest updates,
pinned to full commit SHAs.

Renovate does not update CSharpier. A formatter version bump reformats sources, so upgrade it
deliberately with the reformat in the same PR. CI checks
C# formatting once, from the repository root, on every run.

One rule covers every container image that the workflows and tests name: it keeps its readable
tag with the image index digest, and the runtime pulls the same image even if the tag moves.
Workflow `container` and `services` images and Testcontainers builder arguments are written as
`name:tag@sha256:digest`; an Aspire resource that sets `WithImageTag` follows it with
`WithImageSHA256`. The check reads literal arguments only; a resource left on Aspire's default
image would pass unchecked, so set its tag. The workflows and Testcontainers builders use one
reference per image name. Renovate updates them: besides the workflow images, a custom manager
in `.github/renovate.json` reads each quoted `name:tag@sha256:digest` literal in C# sources, so
one pull request moves the tag and digest in every file that names the image. Aspire digests are
updated by hand. The Testcontainers package pins its own Ryuk image by digest. To move an image
by hand, choose the tag, take the `Digest` line from the following command, and replace the tag
and digest together in every file that names the image:

```sh
docker buildx imagetools inspect postgres:18.6
```

Library project declarations describe the packages their code uses. Review a bot-added
PackageReference against that contract rather than widening architecture assertions to accept
it automatically. Restore, architecture tests and the package-only smoke consumer verify the
resulting graph.

## Local references

`npm --prefix eng/repository run references` checks that the local links in the
repository's Markdown resolve. It parses each Git-tracked or non-ignored `.md` file with
the CommonMark parser
[`mdast-util-from-markdown`](https://github.com/syntax-tree/mdast-util-from-markdown), so
code and HTML, such as a comment around a link, are not read as links. Each inline link,
image and reference definition with a local destination must name a relative path inside
the repository that Git tracks or does not ignore, as the working tree holds it: a deleted
file, ignored build output or an empty directory fails the check. External URLs and
fragment-only links are skipped, and heading anchors are not checked. Each broken link is
reported with its file and line, and the command then exits unsuccessfully.

The check keeps documentation working; it is not a security boundary, because a pull request
runs its own copy of this tooling. Project files are left to the .NET build: restore fails on
a missing solution project, the build fails on a missing `Import`, and the root
[build properties](../../Directory.Build.props) make MSBuild's warning for a missing
`ProjectReference` (MSB9008) an error.

## Commit messages

Commitlint uses `commitlint.config.mjs` and Conventional Commits: a recognized lowercase type,
optional scope and nonempty subject. Subject capitalization and header length are
unrestricted, so both `chore: bump dependencies` and `chore: Bump dependencies` pass, as do
dependency-update titles that name several packages, paths and a group. Body and footer lines
keep `@commitlint/config-conventional`'s 100-character limit, and its other rules remain enabled.
CI and the commit hook use the same configuration; dependency bots receive no validation
bypass.

On a pull request, `Repository checks` lints each commit and the title, both alone and as
the squash subject `<title> (#<number>)`. The repository's squash default uses the title as
the subject on `main` when the PR has more than one commit. The title is read from the event
that started the run, and a re-run reuses that event. Editing a ready PR therefore starts a
new run of the whole workflow (the `edited` event), which cancels the run in progress; this
also applies to body and base-branch edits, and to Release Please, which both pushes to and
edits its PR on a refresh. Edits of a closed PR run no jobs. As on a draft, their skipped gate
never reports under the required name, because branch protection counts a skipped job under
that name as passing. GitHub shows a skipped job's `name` expression unevaluated; evaluated,
it would read `Repository integrity (deferred)`. A `main` push lints its last commit,
which is the only check of a subject edited in the merge dialog.
[`pull-request-title.test.ts`](pull-request-title.test.ts) runs the workflow step against
accepted and rejected titles and requires the `edited` trigger.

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

Suites are selected by project name: Fast `*.Tests`, Library `*.IntegrationTests` and
Wholesale `*.SystemTests` (see the [test guide](../../tests/README.md#suites)). CI does not
select tests by change: [Validate pull requests and main](../../.github/workflows/ci.yml)
runs every Fast and Library project on each ready PR and `main` push, so a test that reads
files outside its project needs no input declaration. Nx builds a test project and the
projects it references before running it. Architecture.Tests references every shipping
package, so its build compiles them all, and it reads their project files in place from the
checkout. Projects do not link files from other projects; a data
fixture belongs to one project and reaches its consumers as that project's copied content.

Tests always execute freshly (`cache: false`); inferred build outputs may be reused from
the local `.nx` cache. Nx runs up to two tasks concurrently by default; CI runs three.
Nx Cloud connections are disabled and no remote cache or distributed execution is configured.
See the [development guide](../../docs/development.md#build) for the workflows and the
[test guide](../../tests/README.md#reports) for report locations.
