# Release operations

The first public versions are Gloaming **0.1.0** on NuGet and the optional
**`@oxface/modular-monolith-patterns@0.1.0`** on npm. The libraries release together;
the application guidance releases independently. Read [compatibility](compatibility.md)
and migration notes before upgrading. Consumers retain exact selected versions and locks.

## Versions and release PRs

[Release Please](../.github/workflows/release-please.yml) prepares one reviewed release PR
for the components with releasable changes. Each component keeps its own version, changelog
and GitHub tag/release; an unchanged component is not released. One PR updates the shared
release manifest. Both components start at 0.1.0.
Before 1.0, features advance the minor version and compatible fixes advance the patch.
Owner review and merge of a release PR authorizes its tagged source releases and registry
publication. **Release and publish** creates the tags/releases, then automatically starts
the relevant publishing workflows at those exact tags. Only newly released components are
published; ordinary pushes do not publish packages. Existing environment rules still apply.
Opening or updating a release PR runs CI. After merging into `main`, registry uploads
wait for a successful `Repository integrity` job from `CI` on the exact tagged commit's
`main` push. Package preparation and testing can run while CI is in progress. A green PR
or a green run on another commit does not satisfy the publish gate.
Release Please owns version updates and tags. Use its native `Release-As` override when
choosing a specific next version. Release branches are reserved for maintaining an older
supported version line alongside development on `main`.

The NuGet version lives in `VersionPrefix` in
[src/Directory.Build.props](../src/Directory.Build.props). Release Please's changelog-only
`go` strategy plus generic version markers updates that property without XML reformatting;
no Go tools or parallel version file are needed. CLR AssemblyVersion remains 1.0.0.0.
The native `node` strategy updates the patterns [package.json](../modular-monolith-patterns/package.json)
and lockfile. The [manifest](../.release-please-manifest.json) records released versions.

The default GitHub token can open release PRs when repository settings permit. GitHub holds
their CI runs for approval: select **Approve workflows to run** in each release PR's merge box.
Configure `RELEASE_PLEASE_TOKEN` with a suitable repository token or GitHub App if those runs
should start without manual approval. See [GitHub's token event rules](https://docs.github.com/en/actions/concepts/security/github_token#when-github_token-triggers-workflow-runs).
This optional token is separate from registry identity.

## Publish packages manually

For initial delivery of an already tagged version or to retry a dispatch, open
**Actions → Publish packages → Run workflow**, keep the branch at **main**, and select
`both`, `nuget`, or `npm`. Leave version fields blank to publish the latest stable GitHub
release for each selected component. With the existing first releases, **both → Run**
starts publication from `gloaming-v0.1.0` and `modular-monolith-patterns-v0.1.0`.
No version entry is required. This workflow does not create tags or change versions.

Latest means the most recently published non-draft, non-prerelease GitHub release matching
that component's tag prefix. It is resolved independently for NuGet and npm across all
release pages, rather than using the repository-wide latest release or version files on
`main`. The selected tag supplies the source used to prepare packages. A missing matching
release or failed lookup fails that component's dispatch instead of falling back to `main`.
The dispatcher summary reports selected tags and links to the publishing workflows.

An explicit `nuget_version` or `npm_version` selects that component's exact version tag,
including an older or prerelease version. Fields for unselected components are ignored.
For example, select `nuget` and enter `0.1.0` to request only `gloaming-v0.1.0`.
The automatic **Release and publish** workflow runs on pushes to `main` and only dispatches
newly created component releases; the manual workflow never runs Release Please.

The dispatcher uses native `gh workflow run --ref TAG` with the built-in GitHub token.
Explicit workflow dispatches start runs even when the tag was created with that token;
they also preserve the tag identity required by the publishing environments. No extra PAT
is required for this handoff. The controller reports dispatch results; follow the separate
**Release NuGet packages** and **Release modular monolith skills** runs for delivery status.

For a pack/test-only run, use the receiver directly with `publish=false`:

```sh
gh workflow run release.yml --repo oxface/gloaming --ref gloaming-v0.1.0 -f publish=false
gh workflow run release-skills.yml --repo oxface/gloaming --ref modular-monolith-patterns-v0.1.0 -f publish=false
```

Use **Publish packages** for publication retries. The tagged receivers also accept
`publish=true`; starting either receiver at `main` fails its tag/version check.

## NuGet

[Release NuGet packages](../.github/workflows/release.yml) runs from the component's
`gloaming-vVERSION` tag. It reads the committed native version and checks agreement with
that tag before preparing packages.

A read-only job executes native `dotnet pack`, package-only consumers and the Kafka journey
against the same archives. It uploads an ordinary Actions artifact. A fresh `nuget` environment
job downloads that artifact by ID, exchanges its publishing identity through `NuGet/login`,
and runs `dotnet nuget push --skip-duplicate`. Matching symbol archives are adjacent to their
packages for native symbol publication. The publisher does not run product consumers or builds.

Configure the `nuget` environment with the intended reviewers/tag rules, variable `NUGET_USER`,
and a NuGet Trusted Publishing policy for `oxface/gloaming`, workflow `release.yml`, environment
`nuget`. Confirm package namespace/account authority. Naming an environment alone does not
configure approval rules. The [package guide](../eng/release/README.md) covers local candidate proofs.

## npm guidance

[Release modular monolith skills](../.github/workflows/release-skills.yml) runs from
`modular-monolith-patterns-vVERSION`. A read-only job builds and tests the actual packed
installation, then creates the distribution through native `npm pack`. A fresh protected
`npm` environment job publishes that tarball with provenance and lifecycle scripts disabled.

Configure the npm trusted publisher for repository `oxface/gloaming`, workflow
`release-skills.yml`, environment `npm`. For initial package creation, use an environment
secret `NPM_BOOTSTRAP_TOKEN` with narrowly scoped publication authority if required. npm attempts
OIDC first and can fall back to that token. After configuring the package publisher, remove
the GitHub bootstrap secret before a validation release so a successful upload verifies OIDC;
then revoke the original npm token. A new trusted-publisher configuration must successfully
publish within two days or it expires, so configure it close to the intended release.
Confirm authority over the `@oxface` scope.

Consumers install the optional project skill from a selected published version:

```sh
npm exec --yes --package=@oxface/modular-monolith-patterns@0.1.0 -- modular-monolith-patterns install --dry-run
npm exec --yes --package=@oxface/modular-monolith-patterns@0.1.0 -- modular-monolith-patterns install
```

The default destination is `.agents/skills/modular-monolith-patterns`. `--target` selects another
location; `--update` replaces an unchanged managed installation. Edited, unmanaged, additional
or symlinked content causes refusal. Review the dry run. See [the guidance package](../modular-monolith-patterns/README.md).

## Failures and retries

Publishing workflows finish after the native registry upload commands. Package tests run
against the candidates before publication. Registry validation and propagation continue
asynchronously, so an immediate public restore/install can return not found after a successful
upload. Public smoke checks are not part of the release gate. A successful publish job records
registry acceptance, not immediate public availability.

GitHub loads each publishing workflow from its selected tag. Workflow changes therefore apply
to new tags; rerunning an older release uses the workflow recorded at that tag, which may
predate the exact-commit CI gate.

If the gate is blocked because the tagged commit's `CI` push run failed or was superseded
by a newer push, inspect that exact run. Rerun it after current `main` CI finishes if it
was cancelled or failed transiently. A source regression needs a new version, not a
different commit's green result. If no exact push run appears, publication times out
without uploading.

If a tag/release exists but dispatch failed, use **Publish packages** above.
Rerunning Release Please alone does not redispatch a release it already created.

Use GitHub's **rerun failed jobs** to reuse a successful preparation's artifact. Native artifact
IDs and job dependencies select that run's outputs; there is no cross-run release-manifest or
resume protocol. Artifacts expire after 30 days in release workflows; diagnostics after seven.

NuGet publication is not an atomic multi-package transaction. `--skip-duplicate` permits normal
retry after partial publication; it does not prove identical hosted content. If symbol upload
failed, use native explicit `.snupkg` push with the retained archives. Allow registry validation
and indexing to complete before checking public consumption. Changed source requires a new version.

npm versions cannot be published twice. After an uncertain upload, inspect the exact version
with `npm view`; do not publish again if that version already exists. GitHub releases identify
tagged source versions; publishing jobs record registry upload results. These workflows do not
promise immediate public availability, indefinite artifact retention,
atomic delivery or custom hosted-content reconciliation.

References: [Release Please](https://github.com/googleapis/release-please-action),
[GitHub token event rules](https://docs.github.com/en/actions/concepts/security/github_token#when-github_token-triggers-workflow-runs),
[native workflow dispatch](https://cli.github.com/manual/gh_workflow_run),
[native release lookup](https://cli.github.com/manual/gh_api),
[Release Please version overrides](https://github.com/googleapis/release-please#how-do-i-change-the-version-number),
[NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
[NuGet push](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-push),
[npm trusted publishers](https://docs.npmjs.com/trusted-publishers/).
