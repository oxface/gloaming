# 0039: Test suites and CI layers

Date: 2026-12-08. Status: Implemented.

## Context

CI had grown layers by appending: a path map and scope job choosing among `off`, `fast`,
`affected` and `full` native modes, smoke and full Wholesale modes, package proof modes, a
script that classified release diffs as version-only, a hard-coded fast project list, Nx
selection proofs, performance report verifiers and tests of the workflow shell itself. Each
mode needed its own regression cases, and contributors had to learn which mode a change
selected.

Gloaming, Umbrine and FullParty then took one CI shape, kept as reusable workflows in
`oxface/workflows`, so that a fix to the shape lands once and each repository keeps only its
commands.

## Decision

A test project's name selects its suite:

| Suffix | Suite | Contents | Runs |
| --- | --- | --- | --- |
| `.Tests` | Fast | Unit, application and in-process integration; the fixture rule is at most one shared PostgreSQL container per project. | Ready PRs when affected; every `main` push and Release Please PR in full. |
| `.IntegrationTests` | Library | Child processes, crash/restart, RabbitMQ and Kafka brokers, timing races, deployment compatibility or anything slow. | Same as Fast. |
| `.SystemTests` | Wholesale | Aspire, real OIDC and Chromium end to end. | Same as Fast. |

A suite name also shows its owner. A family's test project is named `<Family>[Area].<Suite>`,
for example `PersistencePostgres.Tests` under `src/Gloaming.Persistence/tests`, and its
namespaces start with `Gloaming.<Family>[.<Area>].<Suite>`; Wholesale's are `Wholesale.<Suite>`
and `Gloaming.Samples.Wholesale.<Suite>`. Root cross-family suites name no family.

On every validated head, and in the release run before publishing, every library is packed once
and the [PackageSmoke consumer](../../tests/PackageSmoke/README.md) restores the archives from a
fresh package cache. The [suite tests](../../eng/repository/test-suites.test.ts) check that every
test project in the solution is an Nx project with a `test` target in exactly one suite, that
family suites follow the naming and namespace rules, and that no Fast project declares a fixture
type more than once.

The workflows are callers of the shared workflows of `oxface/workflows`, pinned to a commit:

- [`ci.yml`](../../.github/workflows/ci.yml), on ready PRs and every `main` push: jobs
  `checks`, `build`, `test`, `integration`, `app`, `package` and `required`. Each job but
  `required` runs one root npm command, and `checks` first checks the pull request title and
  commit messages with Marketplace actions ([CI](../development.md#ci)). The one required check
  is `ci / required`, which passes only when every other job passed, so adding or renaming a
  job changes no ruleset.
  A draft runs nothing and never reports `ci / required`. Runs of `main` pushes are never
  cancelled, so every merge gets a result of its own.
- [`nightly.yml`](../../.github/workflows/nightly.yml): builds `main` and runs
  `npm run test:extended`, the slow suites that pull requests and `main` pushes skip. No such
  suite exists, so the command reports that and exits 0; a manual run can name another command.
- [`release.yml`](../../.github/workflows/release.yml) publishes releases; see the
  [release pipeline](0035-release-pipeline.md).

The `build` job builds the solution once; the test jobs restore its outputs and do not build.
On an ordinary pull request each test command runs the projects of its suite that Nx finds
affected between the pull request's base and the commit under test (the pull request merged
into its base). A push to `main` and a Release Please pull request run the Fast, Library and
Wholesale suites in full; the release pull request's run is the release validation.
Nx counts the root build properties, central package versions and SDK pin as inputs of every
project, and Architecture.Tests, which reads every project file, depends on every project.

Configuration replaces scripts. The repository provides the commands the shared workflows call
(`eng/repository/test-suite.ts`, `eng/repository/package.ts`); pull request titles and commit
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
