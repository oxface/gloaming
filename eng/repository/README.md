# Repository tooling

Requires Node.js 24.21 or newer within the 24.x line; CI uses the exact version in
[`.node-version`](../../.node-version). Install the committed lockfiles with `npm ci`.
Install the locked tools and run the lightweight integrity checks from any checkout:

```sh
npm ci --prefix eng/repository --ignore-scripts
npm --prefix eng/repository run check
```

`check` verifies TypeScript types, tooling formatting, reference/CI-selection regression cases and
local references. Repository integrity includes it in repository validation, including for
documentation-only PRs. The pre-commit hook runs it for staged documentation, project, workflow and
tooling inputs.
Release workflow regression cases also require Bash and coreutils, provided by CI's Ubuntu
runners. They execute the workflow's release selection and announcement shell against local
inputs and stub GitHub commands; they do not publish packages or execute GitHub's expression engine.

## Local commit checks

After installing the repository tooling, install or refresh the Git hooks from the repository root.

```sh
npm exec --offline --prefix eng/repository -- lefthook install
```

The pre-commit hook runs [`check-staged.ts`](check-staged.ts). It copies the staged index
into a temporary directory with `git checkout-index` and checks that snapshot, so partially
staged files are judged by their staged content and unstaged edits are ignored:

- CSharpier checks the snapshot when a staged path is C#, MSBuild, XML or formatter
  configuration.
- `npm --prefix eng/repository run check` runs in the snapshot when a staged path is under
  `eng/repository` or `.github`, a root manifest, Markdown, a project file or `.gitignore`,
  or when the commit deletes a file. The snapshot links the installed `node_modules`.

The checks run without the hook's `GIT_*` variables and never change files, the index or Git
configuration. The temporary directory is removed afterwards. Commit-message validation runs
separately through commitlint. These checks require the pinned Node/SDK and restored tools,
with no database or broker needed.

Native tests, full-solution style/analyzer verification and package adoption run in the selected
PR workflows. Run relevant checks before review using the
[development commands](../../docs/development.md#repository-checks) and
[test map](../../tests/README.md); committing does not execute those suites.

## Dependency updates

Dependabot groups EF Core, dotnet-ef and Microsoft.Extensions/ASP.NET Core servicing updates
together because EF patch releases can raise their minimum dependency versions. Central package
pins, the Npgsql driver/provider and the EF tool version travel in that update. SDK, Aspire,
telemetry and Testcontainers updates retain their own groups.

Microsoft Agent Framework packages update together so Workflows cannot raise its Agents
dependency above a consumer's central pin. The AI Evaluation packages also update together,
in a group declared before the broader Microsoft.Extensions servicing rule. These groups cover
minor and patch updates; major updates retain individual review.

One npm update entry covers the root Nx manifest, both tool packages and the published skill
package. Nx packages update together; other minor and patch updates share one PR, and
`@types/node` stays on the supported Node 24 line.

Dependabot ignores CSharpier. A formatter version bump reformats sources, which selects
affected native tests, so upgrade it deliberately with the reformat in the same PR. CI checks
C# formatting once, from the repository root, on every run.

Library project declarations describe the packages their code uses. Review a bot-added
PackageReference against that contract rather than widening architecture assertions to accept
it automatically. Restore, architecture tests and package-only consumers verify the resulting
graph. Release consumers read their direct DI/provider versions from the central package file.

## Local references

`npm --prefix eng/repository run references` discovers the repository from the working
directory. It checks Git-tracked files and non-ignored new files, using their working-tree
contents without staging anything. Deleted indexed files are absent targets. Ignored build
output and empty directories cannot satisfy links to retired source.

The supported checks are deliberately bounded:

- Markdown inline links/images and reference definitions: resolve relative file/directory
  targets, URI encoding and escaped parentheses. Ignore fenced examples, inline code,
  comments, URI schemes and fragment-only links. Paths stay portable inside the repository.
- Native solution/project/props/targets files: check literal ProjectReference, Project Path,
  Import Project and Compile/None/Content/EmbeddedResource/AdditionalFiles Include targets,
  including semicolon lists and linked fixtures. Normalize native backslashes.
- Report file and line for each missing/nonportable/unowned target, and exit unsuccessfully.

This is an existence check for the supported syntax, not a Markdown renderer or MSBuild
interpreter. It does not validate heading anchors, external URLs, HTML links, autolinks,
indented code blocks or arbitrary nested Markdown constructs. MSBuild properties, item
expressions, metadata and globs are counted as skipped; conditions and imports are not
executed. Native restore/build and package README adoption remain separate checks. Historical
Git links are verified against local objects when introduced, not fetched during each check.

Regression tests create disposable Git repositories under the system temporary directory and
exercise both valid consumers and actionable failures, including deletion, untracked docs,
ignored output, linked fixtures and command exit status. They remove their fixtures on exit.

## Commit messages

Commitlint uses `commitlint.config.mjs` and Conventional Commits: a recognized lowercase type,
optional scope and nonempty subject. Subject capitalization is unrestricted, so both
`chore: bump dependencies` and `chore: Bump dependencies` pass. Other rules from
`@commitlint/config-conventional` remain enabled. CI and the commit hook use the same
configuration; dependency bots receive no validation bypass.

## Nx task graph and CI selection

The root [Nx configuration](../../nx.json) pins the first-party `@nx/dotnet` plugin
through the root [manifest](../../package.json) and lockfile. MSBuild infers project
references, build dependencies and native `test-dotnet` targets. The native test target
name keeps .NET CI separate from npm packages' own `test` scripts. The [repository tooling](project.json) and [package tooling](../release/project.json)
also expose Nx targets.
The shared [suite entry points](../../docs/development.md#build) use the same
targets locally and in CI. From a capability directory, `npm test` and
`npm run perf` derive their scope from Nx project roots.

Install and restore before using the inferred graph:

```bash
npm ci --ignore-scripts
dotnet restore Gloaming.slnx
npm run nx -- show projects
npm run graph
npm run test:affected -- --base=origin/main
npm test -- -p InboxPostgresTests
npm run nx -- run repository-tools:check
```

Local affected commands include staged and unstaged changes when `--head` is omitted.
CI supplies explicit comparison SHAs.

The ordinary test commands exclude `RuntimeComposition.Tests`, which needs Aspire,
certificate trust and browser setup, and `ArchitectureTests`, which the build and repository job
runs for relevant .NET changes. Wholesale integration and native provider/process
tests remain ordinary inferred tasks and require a Docker-compatible runtime. Nx runs up
to two tasks concurrently by default. CI runs up to three ordinary test projects at a time.
Restore is explicit; inferred builds run without restore and Nx orders their project
dependencies. Tests always execute freshly (`cache: false`);
inferred build outputs may be reused from the local `.nx` cache. Nx Cloud connections are
disabled. No remote cache or distributed execution is configured.

The pinned plugin includes linked C# inputs but omits linked `None` items, including
retained JSON payloads used by deployment and codec consumers. `retainedFixtures` therefore
adds the repository's `Fixtures`/`fixtures` trees and project declarations (also linked as
`None` by architecture tests) as conservative inputs to every native project. A fixture edit can select unrelated tests. This intentionally trades precision
for coverage without maintaining fixture-to-family closures. A deleted fixture path is
also covered by these patterns. New external inputs outside those trees need declared
Nx inputs; custom targets reading files outside their project need their own inputs.
The [main workflow](../../.github/workflows/ci.yml) shares one Git comparison range between
Nx and path filters. PRs compare their base SHA with the checked-out merge SHA. Pushes to
`main` compare against the last successful push run of this workflow so a failed or canceled
run does not drop pending changes from scope. With no usable base, CI runs the fast native
baseline and package smoke. A scoped .NET source or test change still runs Nx affected
tests, even if accompanied by a tooling change. The scope summary records the comparison
range and selected checks or fallback reason.

The [path filters](../../.github/ci-paths.yml) select work without loading Nx. Build and
repository checks, package smoke, and the selected Wholesale host checks start independently
after scope. `Repository integrity` requires successful outcomes and proof outputs for selected
lanes, not merely a successful reusable-workflow result. The fast baseline's explicit
project list lives in `package.json`. Keep it service-free; the full native sweep, broader
Wholesale system and browser tests run nightly and on demand through
[Extended validation](../../.github/workflows/extended-validation.yml),
which shares the repository and Wholesale runtime jobs with required CI but never reports the
required check name. The package consumer and Kafka proofs run on the release PR against
the packed archives, not in extended validation.
See the [development guide](../../docs/development.md#build) for dispatch and
the [test guide](../../tests/README.md) for evidence locations.

The owning native job records the Nx task graphs and reconciles passing TRX evidence for every
selected project. Architecture is verified separately; only affected selection may have an
empty ordinary graph. Wholesale verifies the case identities in the selected system and browser
reports, not the mere presence of an archive. The package verifier requires both successful
commands and their own nonempty summaries. Diagnostic uploads can still retain partial evidence
from a failed run; they do not satisfy the gate. To replay the TRX checks with pinned Node and
`npm ci --prefix eng/repository --ignore-scripts`, use `node eng/repository/verify-test-reports.ts`
with `native <mode> <directory> <plan.json>` or `wholesale <smoke|full> <directory>`.
For reports generated in a different checkout, set `GITHUB_WORKSPACE` to the original workspace
path recorded in their test definitions.

Central package version changes select the fast baseline and package smoke. Use manual
extended validation for dependency or build changes that warrant exercising providers
before merge. Packaged README and Kafka recipe changes select package smoke without
claiming adoption evidence.

`npm --prefix eng/repository run check` verifies environment scopes, the scope summary, gate
handling of check results and local references. After installing root Nx and restoring the solution,
`npm run check:nx` verifies that Nx discovers every declared native test project and that
each is in `Gloaming.slnx`. It exercises affected selection for a leaf library, downstream
application consumers, shared C# fixtures, retained/deleted JSON fixture paths and central
build inputs. It checks the native references of the Wholesale runtime project and its
runtime-only inputs. It also checks that provider test targets disable caching.
These graph proofs do not execute providers or GitHub's expression engine. New ordinary
test projects do not require a family lane entry. A topology change can require the manual
full sweep when the current graph cannot identify a removed dependency's former consumers.
