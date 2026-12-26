# 0039: Test suites and CI layers

Date: 2026-12-08. Status: Implemented.

## Context

CI had grown layers by appending: a path map and scope job choosing among `off`, `fast`,
`affected` and `full` native modes, smoke and full Wholesale modes, package proof modes, a
script that classified release diffs as version-only, a hard-coded fast project list, Nx
selection proofs, performance report verifiers and tests of the workflow shell itself. Each
mode needed its own regression cases, and contributors had to learn which mode a change
selected.

Gloaming then took one CI shape, kept as reusable workflows in `oxface/workflows`.

## Decision

A test project's name selects its suite: Fast (`.Tests`), Library (`.IntegrationTests`) or
Wholesale system (`.SystemTests`). The [test strategy](../../tests/STRATEGY.md) says which
[suffix](../../tests/STRATEGY.md#suite-suffixes) a suite gets and how a suite is
[named](../../tests/STRATEGY.md#one-suite-per-package-and-database).

On every validated head, and in the release run before publishing, every library is packed once
and the [PackageSmoke consumer](../../tests/PackageSmoke/README.md) restores the archives into
its own emptied packages folder. The [suite tests](../../eng/repository/test-suites.test.ts) check that every
Nx project with a `test` target is in exactly one suite and that no Fast project declares a fixture
type more than once. The [architecture tests](../../tests/Architecture.Tests/ProjectNameTests.cs)
check a suite's name and folder, and the build checks its namespaces.

There are two workflows:

- [`ci.yml`](../../.github/workflows/ci.yml), on ready PRs and every `main` push, calls the shared
  workflow of `oxface/workflows`, pinned to the commit of a release: jobs
  `checks`, `build`, `test`, `integration`, `app`, `package` and `required`. Each job but
  `required` runs one root npm command, and `checks` first checks the pull request title and
  commit messages with Marketplace actions ([CI](../development.md#ci)). The one required check
  is `ci / required`, which passes only when every other job passed, so adding or renaming a
  job changes no ruleset.
  A draft runs nothing and never reports `ci / required`. Runs of `main` pushes are never
  cancelled, so every merge gets a result of its own.
- [`release.yml`](../../.github/workflows/release.yml) holds the whole release; see the
  [release pipeline](0035-release-pipeline.md).

The `build` job builds the solution once; the test jobs restore its outputs and do not build.
An ordinary pull request tests only the projects that its change affects, and a push to `main`
and a Release Please pull request test every project; the test strategy says
[when each stage runs](../../tests/STRATEGY.md#when-they-run), and [CI](../development.md#ci) how
Nx finds the affected projects.

Configuration replaces scripts. The repository provides the commands the shared workflow calls
(the root `package.json` scripts); pull request titles and commit
messages are checked by Marketplace actions, and action SHA pins by the repository's Actions
setting.

### Not used

- A path map, scope job or selection modes beyond Nx affected selection on pull requests.
- A release version-only classifier or a hard-coded fast project list.
- Nx selection proofs; the suite membership test covers selection.
- Performance suites, run wrappers or report verifiers: no threshold or reader consumed the
  reports.
- Host-smoke runs or system/browser runs separate from the Wholesale suite.
- Tests of the workflow YAML or its shell steps.

## Consequences

An ordinary pull request runs only the tests its change reaches through project references and
the shared build inputs. A test that reads another project's files without referencing that
project can miss a change on its pull request; the merge's `main` push runs those suites in
full and
reports which merge broke it. A change that breaks packing or the smoke consumer fails its own
PR. A test placed in the wrong suite runs at the wrong time, so suite names are reviewed like
code. Coverage can grow by adding projects to a suite rather than adding modes. A change to the
CI shape is made in `oxface/workflows` and reaches Gloaming when the pin moves.
