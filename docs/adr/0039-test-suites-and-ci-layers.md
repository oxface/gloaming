# 0039: Test suites and CI layers

Date: 2026-12-08. Status: Implemented.

## Context

CI had grown by appending: a path map and a scope job that chose among modes, further modes for smoke,
Wholesale and package proofs, a script that classified release diffs, a hard-coded list of fast projects,
proofs of the selection by Nx, verifiers of performance reports, and tests of the workflow's shell. Each mode
needed regression cases of its own, and contributors had to learn which mode a change selected.

Gloaming then took one CI shape, kept as reusable workflows in `oxface/workflows`.

## Decision

**A test project's name selects its suite:** Fast (`.Tests`), Library (`.IntegrationTests`) or Wholesale
system (`.SystemTests`). The [test strategy](../../tests/STRATEGY.md#suite-suffixes) says which suffix a suite
gets and which tests check it.

**Every ready pull request and every push to `main` runs every suite**
([when they run](../../tests/STRATEGY.md#when-they-run)), and packs every library once for the
[PackageSmoke consumer](../../tests/PackageSmoke/README.md). One job builds the solution, and the test jobs
don't build. A draft runs nothing. Runs of `main` pushes are never cancelled, so every merge gets a result of
its own.

**CI is a call of the shared workflow** of `oxface/workflows`, pinned to the commit of a release. Its
[jobs](../development.md#ci) run the root npm commands of this repository. The one required check is
`ci / required`, which passes only when every other job passed, so adding or renaming a job changes no
ruleset. The release has [a workflow of its own](0035-release-pipeline.md).

**Configuration replaces scripts.** The platform's own `dotnet test --test-modules` runs a suite, with one file
pattern for each suffix, and for the Library suite one for each of its two parallel jobs. Marketplace actions
check pull request titles and commit messages, and the repository's Actions setting requires pinned actions.

### Not used

- Nx, or another selection of the projects a pull request affects. In December 2026 a full run took
  10:45 without Nx (median of 3) and 10:40 with it (median of 20 `main` runs). Selection saved about
  2 minutes on a typical pull request, less than two runs of the same tests can differ by. It cost
  about 1,650 lines and a dependency with five update pull requests in five weeks, and it could miss
  a test that reads another project's files without referencing it. The .NET SDK's own
  `dotnet test --affected-tests`, which is experimental, could bring selection back without Nx.
- A path map, scope job or selection modes.
- A release version-only classifier or a hard-coded fast project list.
- Performance suites, run wrappers or report verifiers: no threshold or reader consumed the
  reports.
- Host-smoke runs or system/browser runs separate from the Wholesale suite.
- Tests of the workflow YAML or its shell steps.

## Consequences

A change that breaks a test, packing or the smoke consumer fails its own PR. A pull request that
changes only documents takes as long as any other. A test placed in the wrong suite runs in the
wrong job, so suite names are reviewed like code. Coverage can grow by adding projects to a suite
rather than adding modes. A change to the CI shape is made in `oxface/workflows` and reaches
Gloaming when the pin moves.
