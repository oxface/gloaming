# 0039: Test suites and CI layers

Date: 2026-12-08. Status: Implemented. Workflow and suite selection are in effect on `main`,
and every Fast project shares at most one PostgreSQL container; the
[suite tests](../../eng/repository/test-suites.test.ts) reject a Fast project that declares a
fixture type more than once.

CI had grown layers by appending: a path map and scope job choosing among `off`, `fast`,
`affected` and `full` native modes, smoke and full Wholesale modes, package proof modes, a
script that classified release diffs as version-only, a hard-coded fast project list, Nx
selection proofs, performance report verifiers and tests of the workflow shell itself. Each
mode needed its own regression cases, and contributors had to learn which mode a change
selected.

## Decision

A test project's name selects its suite:

| Suffix | Suite | Contents | Runs |
| --- | --- | --- | --- |
| `.Tests` | Fast | Unit, application and in-process integration; the fixture rule is at most one shared PostgreSQL container per project. | Every ready PR and `main` push. |
| `.IntegrationTests` | Library | Child processes, crash/restart, RabbitMQ and Kafka brokers, timing races, deployment compatibility or anything slow. | Same as Fast. |
| `.SystemTests` | Wholesale | Aspire, real OIDC and Chromium end to end. | Release PR and nightly. |
| `.PerformanceTests` | Performance | BenchmarkDotNet suites; the Wholesale load test runs as the `performance` target of `Wholesale.SystemTests`. Reports only, no threshold. | Manual nightly run. |

On every ready PR and `main` push, and in the release run before publishing, every library is
packed once and the [PackageSmoke consumer](../../tests/PackageSmoke/README.md) restores the
archives from a fresh package cache. npm scripts call Nx directly with these name patterns.
One repository test checks that every test project in the solution is an Nx project with a
`test` target in exactly one suite.

There are five workflows:

- [`ci.yml`](../../.github/workflows/ci.yml), on ready PRs and `main` pushes: repository checks
  (formatting, style and analyzers, warnings-as-errors build, tooling checks including action
  SHA pins and local references, the skill package check and commitlint), every Fast and
  Library test, and pack plus PackageSmoke in parallel with the tests. A same-repository
  Release Please PR (any `release-please--` branch) also runs the Wholesale suite. The
  required `Repository integrity` job passes only when the checks, the tests and the package
  smoke passed; for any `release-please--` branch, including a fork's, the Wholesale suite
  must have passed as well. Drafts and closed
  PRs (which still receive `edited`) allocate no runners, and their skipped gate never reports
  under that name, because a skipped job counts as passing for branch protection. GitHub shows
  a skipped job's `name` expression unevaluated; evaluated, it would read
  `Repository integrity (deferred)`.
- [`wholesale.yml`](../../.github/workflows/wholesale.yml), reusable: the Wholesale suite. An
  input adds performance suites and uploads their reports.
- [`nightly.yml`](../../.github/workflows/nightly.yml): scheduled and manual Wholesale runs;
  a manual run can select performance suites.
- [`nuget-packages.yml`](../../.github/workflows/nuget-packages.yml), reusable: packs every
  library from one source, requires exactly each `src/Gloaming.<Family>/Gloaming.<Package>`
  package and its symbols, uploads them as an artifact and, when asked, runs PackageSmoke
  against that artifact. `ci.yml` and `release.yml` both ask; `release.yml` packs the
  release tag.
- [`release.yml`](../../.github/workflows/release.yml) publishes releases; see
  [publish on release PR merge](0038-publish-on-release-merge.md).

Configuration replaces scripts. Every validated run tests every Fast and Library project, so
no test declares the files it reads, and no change can leave out a Fast or Library test it
affects. Filtered
Wholesale runs use the test runner's `--minimum-expected-tests 1` rather than report
verifiers.

## Removed

The path map, scope job and selection modes, including Nx affected selection; the release
version-only classifier; the fast
project list; Nx selection proofs, replaced by the suite membership test; performance run
wrappers and report verifiers; host-smoke and separate system/browser runs; and
workflow-shell regression tests, except those of the NuGet pack and publishing steps, the
`Repository integrity` gate and the pull-request title check. The release workflow's tag
selection and announcement run a [script](../../eng/release/release.sh) whose tests call it
directly.

## Consequences

Every ready PR and `main` push runs every Fast and Library test and the package smoke. That
costs a few minutes compared with selecting affected tests, and in exchange no run can pass
without the Fast and Library tests a change reaches, and a change that breaks packing or the
smoke consumer fails its own PR. The pack and smoke run beside the tests, which take longer.
Ordinary PRs do not run Wholesale. Breakage there
surfaces on the release PR or nightly; maintainers can dispatch the nightly workflow before
merging a risky change. A test placed in the wrong suite runs at the wrong time, so suite
names are reviewed like code. Coverage can grow again by adding projects to a suite rather
than adding modes.

## Amendment 2026-12-12: family-qualified suite names

A suite name also shows its owner. A family's test project is named `<Family>[Area].<Suite>`,
for example `PersistencePostgres.Tests` under `src/Gloaming.Persistence/tests`, and its
namespaces start with `Gloaming.<Family>[.<Area>].<Suite>`; Wholesale's are `Wholesale.<Suite>`
and `Gloaming.Samples.Wholesale.<Suite>`. Root cross-family suites name no family. The suite
membership tests in [`test-suites.test.ts`](../../eng/repository/test-suites.test.ts) check
both rules.
