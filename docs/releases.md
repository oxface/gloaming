# Release operations

The first public versions are Gloaming **0.1.0** on NuGet and the optional
**`@oxface/modular-monolith-patterns@0.1.0`** on npm. The libraries release together;
the application guidance releases independently. Read [compatibility](compatibility.md)
and migration notes before upgrading. Consumers retain exact selected versions and locks.

## Versions and release PRs

[Release Please](../.github/workflows/release-please.yml) owns component version PRs,
changelogs, GitHub tags/releases and its PR labels. Both components start at 0.1.0.
Before 1.0, features advance the minor version and compatible fixes advance the patch.
Owner review and merge of a release PR authorizes its tagged source release; registry
publication is a separate manual workflow.

The NuGet version lives in `VersionPrefix` in
[src/Directory.Build.props](../src/Directory.Build.props). Release Please's changelog-only
`go` strategy plus generic version markers updates that property without XML reformatting;
no Go tools or parallel version file are needed. CLR AssemblyVersion remains 1.0.0.0.
The native `node` strategy updates the patterns [package.json](../modular-monolith-patterns/package.json)
and lockfile. The initially empty [manifest](../.release-please-manifest.json) is release bookkeeping.

Configure `RELEASE_PLEASE_TOKEN` with a suitable repository token or GitHub App if generated
PRs must trigger normal CI. The default GitHub token can open PRs when settings permit, but
its events do not trigger other ordinary workflows. This token is separate from registry identity.

## NuGet

Run [Release NuGet packages](../.github/workflows/release.yml) manually from the component's
`gloaming-vVERSION` tag. The workflow reads the committed native version and checks agreement
with that tag. Leave `publish` false to pack/test only; enable it for registry delivery.

A read-only job executes native `dotnet pack`, package-only consumers and the Kafka journey
against the same archives. It uploads an ordinary Actions artifact. A fresh `nuget` environment
job downloads that artifact by ID, exchanges its publishing identity through `NuGet/login`,
and runs `dotnet nuget push --skip-duplicate`. Matching symbol archives are adjacent to their
packages for native symbol publication. The publisher does not run product consumers or builds.
A separate read-only job restores and runs a basic public core consumer after publication.

Configure the `nuget` environment with the intended reviewers/tag rules, variable `NUGET_USER`,
and a NuGet Trusted Publishing policy for `oxface/gloaming`, workflow `release.yml`, environment
`nuget`. Confirm package namespace/account authority. Naming an environment alone does not
configure approval rules. The [package guide](../eng/release/README.md) covers local candidate proofs.

## npm guidance

Run [Release modular monolith skills](../.github/workflows/release-skills.yml) from
`modular-monolith-patterns-vVERSION`. A read-only job builds and tests the actual packed
installation, then creates the distribution through native `npm pack`. A fresh protected
`npm` environment job publishes that tarball with provenance and lifecycle scripts disabled.
Another read-only job installs the public package, runs `npm audit signatures`, checks the
CLI version and exercises installation dry run.

Configure the npm trusted publisher for repository `oxface/gloaming`, workflow
`release-skills.yml`, environment `npm`. For initial package creation, use an environment
secret `NPM_BOOTSTRAP_TOKEN` with narrowly scoped publication authority if required. npm attempts
OIDC first and can fall back to that token; configure the package publisher and revoke/remove
the bootstrap token after first publication. Confirm authority over the `@oxface` scope.

Consumers install the optional project skill from a selected published version:

```sh
npm exec --yes --package=@oxface/modular-monolith-patterns@0.1.0 -- modular-monolith-patterns install --dry-run
npm exec --yes --package=@oxface/modular-monolith-patterns@0.1.0 -- modular-monolith-patterns install
```

The default destination is `.agents/skills/modular-monolith-patterns`. `--target` selects another
location; `--update` replaces an unchanged managed installation. Edited, unmanaged, additional
or symlinked content causes refusal. Review the dry run. See [the guidance package](../modular-monolith-patterns/README.md).

## Failures and retries

Use GitHub's **rerun failed jobs** to reuse a successful preparation's artifact. Native artifact
IDs and job dependencies select that run's outputs; there is no cross-run release-manifest or
resume protocol. Artifacts expire after 30 days in release workflows; diagnostics after seven.

NuGet publication is not an atomic multi-package transaction. `--skip-duplicate` permits normal
retry after partial publication; it does not prove identical hosted content. If symbol upload
failed, use native explicit `.snupkg` push with the retained archives. Indexing is asynchronous;
a hosted smoke failure can be retried after indexing. Changed source requires a new version.

npm versions cannot be published twice. After an uncertain upload, inspect the exact version
with `npm view`, then rerun the hosted smoke if it already exists. Inspect unexpected registry
state rather than suppress errors. GitHub releases identify tagged source versions; publishing
jobs establish registry delivery. This workflow does not promise indefinite artifact retention,
atomic delivery or custom hosted-content reconciliation.

References: [Release Please](https://github.com/googleapis/release-please-action),
[NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
[NuGet push](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-push),
[npm trusted publishers](https://docs.npmjs.com/trusted-publishers/).
