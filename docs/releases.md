# Release operations

Gloaming publishes its .NET libraries together on NuGet. The optional
`@oxface/modular-monolith-patterns` package has its own version on npm. Each component
has its own changelog, tag and GitHub Release. Read [compatibility](compatibility.md)
and the changelog's breaking changes before upgrading, and retain exact versions and locks.

## From PR to publish

Ordinary PRs run the repository checks and affected tests. The rolling release PR runs the
full validation once, before merge. Squash-merging a green release PR is the publication
decision; nothing reruns the suites afterwards and there is no per-release deployment approval.
[Configure publishing](#configure-publishing) before merging the first release PR.

1. Merge ordinary PRs after their CI passes. On each `main` push,
   [Release](../.github/workflows/release.yml) runs Release Please, which opens or refreshes
   the rolling release PR, even when the release notes have not changed. Release Please
   builds the notes from the conventional commit subjects on `main`. The repository checks
   lint each PR commit and the PR title, which becomes the subject when a multi-commit PR is
   squash-merged; see [commit messages](../eng/repository/README.md#commit-messages). Keep
   that subject when squash-merging; an edited one is linted only after it reaches `main`.
2. Review the release PR and its proposed versions. If GitHub holds the bot's CI, select
   **Approve workflows to run** on the PR. Approve only when you intend to release: for a
   Release Please PR (any `release-please--` branch), **Repository integrity** requires the
   repository checks, including the npm skill check, and the
   [full validation](../.github/workflows/full-validation.yml): every Fast and Library test,
   the Wholesale system/browser suite and the NuGet package smoke. Wait for it to pass on the
   current PR head.
3. Before squash-merging, confirm the successful run validated the current `main` and the
   current PR head. Inspect the validation checkout's merge commit and compare its first
   parent to current `main` and second parent to the PR head. The live PR base shown by
   GitHub is not evidence of what the run checked. If `main` advanced, wait for Release
   Please to refresh the proposal and validate it again. The refresh is asynchronous and
   branch protection does not require PRs to be up to date.
4. Squash-merge the release PR. The **Release** run for that merge then:
   - tags the merge commit and creates a **draft** GitHub Release for each released component;
   - packs each component from its tag, in a read-only job without registry identity;
   - publishes the archive from that same run in a separate job, with trusted publishing, and
     fails if the registry already has that version;
   - publishes the draft GitHub Release only after its registry upload succeeded.

Verify the registry versions and that each GitHub Release is no longer a draft. The release
PR is labeled `autorelease: tagged` as soon as its tags exist.

Release Please updates the shared [manifest](../.release-please-manifest.json) and the
component's own version: `VersionPrefix` in [src/Version.props](../src/Version.props)
and the marked install command in the root [README](../README.md), or the npm
[package.json](../modular-monolith-patterns/package.json) and lockfile.
The grouped PR title names the release branch (`chore: release main`); the PR body lists
the selected component versions. One grouped PR can contain two different versions.
The .NET version marker preserves XML formatting and the independent CLR AssemblyVersion.
Packaged README links resolve against the component's release tag, `gloaming-v<version>`.
Before 1.0, features advance the minor version and compatible fixes advance the patch.
For a deliberate next version, use Release Please's `Release-As` override. The default GitHub
Actions token can open release PRs and create tags when allowed by repository settings. An
optional `RELEASE_PLEASE_TOKEN` can be configured separately from registry publishing credentials.

## Changelog selection

The [NuGet changelog](../CHANGELOG.md) describes changes relevant to package consumers.
The root component in [Release Please's config](../release-please-config.json) excludes
GitHub automation, repository checks, application patterns, and standalone sample, test, and
benchmark directories. The repository checks fail until every tracked directory in a
`src/Gloaming.<Family>/` folder, other than its `Gloaming.*` package projects and `docs`, is on
the exclusion list, and until every listed path exists. The npm component has its own
selection.

The path filter uses the changed paths reported by GitHub. A mixed commit stays eligible
when at least one reported path is outside the excluded directories, such as library source,
a central dependency pin, or the [pack arguments](../eng/release/pack.rsp). Keep
artifact-defining settings in these shared package inputs, not in the workflow that calls
the pack command.

For a rename, Release Please uses the destination path, not the old path. Moving shipped
source into an excluded sample or test directory can therefore hide a package change from
release notes. If the move changes shipped behavior, include a corresponding change outside
the exclusions, such as updating the owning package's README to describe the removal. Before
squash-merging, verify that this change and the move will land in the same release-facing
commit.

The filter matches directories, not individual files or commit scopes. For repository-only
changes outside the exclusions (such as root npm tooling pins), use a non-releasing type
such as `chore`, `ci`, `docs`, or `test`. For package changes, write release-facing subjects
that describe what consumers need to know.

## Configure publishing

1. In GitHub, open **Settings → Environments**. For `nuget` and `npm`, set **Deployment
   branches and tags** to **Selected branches and tags** with one rule: ref type **Branch**,
   name `main`. Neither needs **Required reviewers**. Keep the `NUGET_USER` variable in `nuget`.
2. Configure trusted publishing on both registries for GitHub owner `oxface`, repository
   `gloaming`, and workflow filename `release.yml` (not the Actions display name).
   - **NuGet.org → account menu → Trusted Publishing**: add the policy under the owner of the
     Gloaming packages with environment `nuget`, covering the released packages. Before merging
     a release PR that adds a new package ID, verify the policy allows first-time publishing
     for that ID. The first release containing [`Gloaming.Json`](../src/Gloaming.Json/README.md)
     needs this scope because Messaging, EF event storage and EF auditing depend on it.
   - **npmjs.com → `@oxface/modular-monolith-patterns` → Settings → Trusted Publisher**:
     use GitHub Actions with environment `npm` and allow direct `npm publish`.

   The workflow does not use registry tokens or repository secrets for publishing.
3. In **Settings → Rules → Rulesets**, keep an active tag ruleset that targets
   `refs/tags/gloaming-v*` and `refs/tags/modular-monolith-patterns-v*`, restricts updates and
   deletions, and has no bypass list. On `oxface/gloaming` it is **Release tag protection**.
   Recovery publishes whatever commit a release tag names, so the ruleset enforces that a
   release tag never moves or disappears (see [Failures and retries](#failures-and-retries)).

## Package smoke

The [NuGet package workflow](../.github/workflows/nuget-packages.yml) packs the libraries and
symbols once. In the full validation on the release PR and nightly it also runs the
[PackageSmoke consumer](../tests/PackageSmoke/README.md) against those archives. Ordinary PRs
do not pack. The
[package guide](../eng/release/README.md) covers local packing. For npm, the release job packs
the skill from its tag and runs the installer suite against the tarball it hands to the
publisher. Release runs retain the package artifacts for 30 days.

To install a selected published skill version, see the [guidance package](../modular-monolith-patterns/README.md).

## Failures and retries

- A failure after the merge leaves the tag and a draft GitHub Release. When the failed job
  uploaded nothing, rerun the failed jobs on that **Release** run; jobs that succeeded keep
  their result.
- Publishing fails closed on a version the registry already has. NuGet refuses each package
  version it already has, and the npm job fails when npm lists the version. The GitHub
  Release then stays a draft, so a release announces only what its own run published.
  Rerunning a version that already reached a registry fails by design.
- After a partial publish, for example when some NuGet packages were pushed before a failure,
  release the next patch version with a new release PR. If no releasable commit has merged
  since the tag, use the `Release-As` override. The partly published version keeps its tag
  and its draft GitHub Release; never move or delete a tag that a registry has accepted.
  Packages are pushed in file-name order, so a pushed package can depend on a sibling that
  was never pushed: unlist the partly published version's packages on NuGet.org so that new
  installs do not select it.
- If the run can no longer be rerun, or its Release Please job failed after creating the tags,
  open **Actions → Release → Run workflow** on `main` and enter the tag, such as
  `gloaming-v0.1.3`. Recovery packs that tag, publishes it and then publishes the draft. It
  only accepts a lightweight tag of a commit on `main`. npm provenance names the commit of
  the run that publishes, so npm recovery publishes only from a run of the tag commit; once
  `main` has advanced, release a new version instead.
- For a source failure in a tagged release, fix forward with a new version. Never overwrite a
  published version.
- Uploads are not an atomic transaction. After a partial or ambiguous result, inspect the
  registries against the exact version. Public install/restore can lag registry acceptance.

References: [GitHub environment setup](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments),
[NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
[npm trusted publishers](https://docs.npmjs.com/trusted-publishers/), and
[Release Please manifest options](https://github.com/googleapis/release-please/blob/main/docs/manifest-releaser.md).
