# Release operations

Gloaming publishes its .NET libraries together on NuGet, with one changelog, tag and GitHub
Release per version. The [modular monolith patterns](../modular-monolith-patterns/README.md)
are not published; consumers install them from a release tag. Before upgrading, read
[upgrading](upgrading.md), [compatibility](compatibility.md) and the changelog's breaking changes, and
retain exact versions and locks.

## From PR to publish

Every PR runs the repository checks, the NuGet pack with the package smoke, and every test suite,
Wholesale included ([CI](development.md#ci)); so does the rolling release PR, before its merge.
Squash-merging a green release PR is the decision to release. Publication does not wait for
the merge's `main`-push validation; the release run checks only the archives it packs from
the tag, with the package smoke. Each release then needs the maintainer's approval before anything
is published. Publishing needs the settings under [Configure publishing](#configure-publishing).

1. Merge ordinary PRs after their CI passes. On each `main` push,
   [Release](../.github/workflows/release.yml) runs Release Please, which opens or refreshes
   the rolling release PR, even when the release notes have not changed. Release Please
   builds the notes from the conventional commit subjects and breaking-change footers on
   `main` ([curating the notes](#curating-the-notes)). The repository checks
   lint each PR commit and the PR title, which becomes the subject when a multi-commit PR is
   squash-merged; see [commit messages](../eng/repository/README.md#commit-messages) for their
   form and the [commit message rules](conventions/repository.md#commit-messages) for their
   type and breaking entries. Keep
   that subject when squash-merging; an edited one is linted only after it reaches `main`.
2. Review the release PR and its proposed versions. If GitHub holds the bot's CI, select
   **Approve workflows to run** on the PR. Approve only when you intend to release: for a
   Release Please PR (any `release-please--` branch), **ci / required** requires the
   repository checks, every Fast, Library and Wholesale system/browser test and the NuGet
   package smoke. Wait for it to pass on the current PR head.
3. Before squash-merging, confirm the successful run validated the current `main` and the
   current PR head. Inspect the validation checkout's merge commit and compare its first
   parent to current `main` and second parent to the PR head. The live PR base shown by
   GitHub is not evidence of what the run checked. If `main` advanced, wait for Release
   Please to refresh the proposal and validate it again. The refresh is asynchronous and
   branch protection does not require PRs to be up to date.
4. Squash-merge the release PR. The **Release** run for that merge then:
   - tags the merge commit and creates a **draft** GitHub Release;
   - checks that the tag is the merged release commit, packs the libraries from it, which
     [validates them](conventions/repository.md#package-validation), in a read-only job without
     registry identity, and runs the package smoke on those archives;
   - stops at **Waiting** until the maintainer approves the `nuget` environment for this release;
   - publishes the archives from that same run in a separate job, with trusted publishing, and
     fails if the registry already has that version;
   - publishes the draft GitHub Release, in a last job, only after the registry upload succeeded.

   Approve only if the release should still go out: a version on NuGet.org can be unlisted, but
   not replaced or deleted.

   While an approval is open, the run holds the workflow's concurrency group, so later pushes to
   `main` do not refresh the release PR until it is approved or cancelled.

Verify the registry versions and that the GitHub Release is no longer a draft. The release
PR is labeled `autorelease: tagged` as soon as its tag exists. Then
[move the validation baseline](#move-the-validation-baseline).

Release Please updates the [manifest](../.release-please-manifest.json), `VersionPrefix` in
[src/Version.props](../src/Version.props), the marked install command in the root
[README](../README.md) and the two marked install commands in the
[patterns README](../modular-monolith-patterns/README.md).
The PR title names the release branch (`chore: release main`); the PR body lists
the selected version.
Keep `separate-pull-requests` in the config: without it the release PR's title and branch name
change, and an open release PR is orphaned.
The .NET version marker preserves XML formatting and the independent CLR AssemblyVersion.
Packaged README links resolve against the release tag, `gloaming-v<version>`.
Before 1.0, features advance the minor version and compatible fixes advance the patch.
For a deliberate next version, use Release Please's `Release-As` override. The default GitHub
Actions token can open release PRs and create tags when allowed by repository settings. When the
secret `RELEASE_PLEASE_TOKEN` is set, separate from registry publishing credentials, the workflow
uses it instead, and the release PR's checks start by themselves: GitHub holds the run that a push
with the default token starts until someone approves it. The secret needs a fine-grained token for
this repository with read and write access to contents, pull requests and issues. A run with an
expired token fails; it does not fall back to the default token. Store a new token in the secret,
or delete the secret to use the default token, and select **Re-run failed jobs**.

## Move the validation baseline

[Package validation](conventions/repository.md#package-validation) compares each package with the
release that `GloamingPackageBaselineVersion` in [`src/Version.props`](../src/Version.props) names.
Release Please does not change it: it raises `VersionPrefix` before nuget.org has that version.
While the baseline is older than the last release, a break of what that release added goes
unreported.

After a release is published and nuget.org serves its packages, one pull request:

1. sets `GloamingPackageBaselineVersion` to the released version;
2. deletes every `CompatibilitySuppressions.xml` under `src/`;
3. removes each `GloamingNewSinceBaseline` property from the package projects, or sets it to the
   released version for a package that this release does not have either.

`npm run package` then passes, or names a change on `main` since that release, which is repaired
or suppressed as the [rule](conventions/repository.md#package-validation) says.

## Changelog selection

The [NuGet changelog](../CHANGELOG.md) describes changes relevant to package consumers.
The [Release Please config](../release-please-config.json) excludes
GitHub automation, repository checks, application patterns, and standalone sample and test
directories. The repository checks fail until every tracked directory in a
`src/Gloaming.<Family>/` folder, other than its `Gloaming.*` package projects and `docs`, is on
the exclusion list, and until every listed path exists. A commit that changes only the
application patterns therefore appears in no changelog; compare the folder between release tags.

Release Please reads only the newest `commit-search-depth` commits of `main`, 2000 in the
[config](../release-please-config.json). When the last release lies further back, the oldest
entries drop out of the notes with only a warning in the run log. Each commit that it reads costs
about one request, so a run costs about as many requests as there are commits since the last
release. A run that passes the token's hourly limit fails; rerun it when the limit has reset, or
leave it to the next push to `main`. Raise the value again before a release gathers that many
commits, and with it the `release-please` job's `timeout-minutes` in
[release.yml](../.github/workflows/release.yml): a run takes about five minutes for each 1000
commits that it reads.

The path filter uses the changed paths reported by GitHub. A mixed commit stays eligible
when at least one reported path is outside the excluded directories, such as library source,
a central dependency pin, or the [package properties](../src/Directory.Build.props). Keep
artifact-defining settings in these shared package inputs, not in the workflow that calls
the pack command.

For a rename, Release Please uses the destination path, not the old path. Moving shipped
source into an excluded sample or test directory can therefore hide a package change from
release notes. If the move changes shipped behavior, include a corresponding change outside
the exclusions, such as updating the owning package's README to describe the removal. Before
squash-merging, verify that this change and the move will land in the same release-facing
commit.

The path filter matches directories, not individual files or commit scopes. Non-library commits
stay out of the notes through the excluded paths, through the hidden types (only `feat`, `fix`,
`perf` and `revert` are listed) and through the
[commit message rules](conventions/repository.md#commit-messages), which keep `feat`, `fix` and
`perf` for changes to a shipped package. A breaking commit and a `revert` are listed whatever
their type or scope. The version is computed from all commits that pass the path filter, hidden
ones included. To correct a wrong entry from a merged pull request, add a commit override to its
body ([curating the notes](#curating-the-notes)).

### Curating the notes

Each release-facing commit becomes one entry, from its subject. A `BREAKING CHANGE:` footer, or
`!` after the type, also lists it under breaking changes, with the footer's text or, when only
`!` marks it, the subject. A squash merge
uses the message written at merge time, so that message decides the notes for the whole PR.
Release Please splits one message into several entries at each blank line followed by a
conventional header of a standard type (`feat`, `fix`, `docs`, `refactor`, `perf`, `test`,
`build`, `ci`, `chore`, `style` or `revert`); only the first header may carry `!`, so mark a
later breaking entry with its own footer.

Before 1.0, `!` is enough to mark a breaking commit. Its footer need not list every public change.
When both revisions have [public API files](conventions/dotnet.md#public-api-files), compare them
with `git diff <previous release tag> -- '*PublicAPI.Unshipped.txt'`. For packages missing a baseline
on either side, compare the public declarations in source too.

To correct the notes of a merged PR, put a commit override in its body. For example, to hide
a PR whose changes need no entry, use this block.

```text
BEGIN_COMMIT_OVERRIDE
chore: omit intermediate changes
END_COMMIT_OVERRIDE
```

The next Release Please run replaces the whole message of each commit it associates with that PR,
including any breaking footer. Every commit that passes the path filter gets the same replacement,
even a commit whose original type was hidden. Use a listed replacement only when exactly one commit
passes. To hide a whole PR, use a single header of a hidden type, such as
`chore: omit intermediate changes`, with no `!`, body or footer. Preserve any changes consumers still
need in [upgrading](upgrading.md) or in the override of a PR with one eligible commit. When moving an
entry, end its subject with the original PR number in parentheses, as in `(#N)`. The entry's commit
link is still a commit of the PR that carries it. Check the generated notes before release.

Never write the begin marker outside an override. Release Please reads from its first occurrence
anywhere in the PR body, even in a code span, to the next begin marker, the end marker or the end of
the body, whichever comes first. Blank text leaves the original messages intact. Any other text
replaces them. Only the parts that parse as listed messages appear in the notes. The end marker alone
changes nothing.

A commit pushed to `main` without a PR has no body to correct. Change the notes only through commit
messages and overrides. The release PR's `CHANGELOG.md` is regenerated on every run.

## Configure publishing

1. In GitHub, open **Settings → Environments**. For `nuget`, set **Deployment
   branches and tags** to **Selected branches and tags** with one rule: ref type **Branch**,
   name `main`. Under **Required reviewers**, set the maintainer, who approves each release. Keep
   the `NUGET_USER` variable in `nuget`.
2. Configure trusted publishing for GitHub owner `oxface`, repository
   `gloaming`, and workflow filename `release.yml` (not the Actions display name).
   - **NuGet.org → account menu → Trusted Publishing**: add the policy under the owner of the
     Gloaming packages with environment `nuget`, covering the released packages. Before merging
     a release PR that adds a new package ID, verify the policy allows first-time publishing
     for that ID.

   The workflow does not use registry tokens or repository secrets for publishing.
3. In **Settings → Rules → Rulesets**, keep an active tag ruleset that targets
   `refs/tags/gloaming-v*` and `refs/tags/modular-monolith-patterns-v*`, restricts updates and
   deletions, and has no bypass list. On `oxface/gloaming` it is **Release tag protection**.
   The ruleset keeps a release tag in place for consumers and for a later rerun. The release run
   itself also checks that the tag is the merged release commit; when that check fails, release the
   next patch version (see [Failures and retries](#failures-and-retries)).

## Package smoke

The release run packs the libraries from the tag and runs the
[package smoke](development.md#package-candidates-and-smoke) on those archives before any of them is
published. It asks for the version its tag names, so a tag whose committed version differs fails
the smoke. A failed smoke pushes no NuGet package and leaves the tag and
its draft GitHub Release. Release runs retain the package artifacts for 30 days.

## Failures and retries

- A failure after the merge leaves the tag and a draft GitHub Release. As long as nothing was
  uploaded, rerun jobs of that same **Release** run, within the 30 days that GitHub allows reruns
  and the run keeps its packages:
  - Only `package` or `publish` failed: select **Re-run failed jobs**. Jobs that succeeded keep
    their result. When `package` failed because the tag is not the merged release commit, a rerun
    fails again: release the next patch version.
  - `release-please` failed and `package` was skipped: select **Re-run failed jobs**, or wait for
    the next `main` push. Release Please finds the merged release PR again by its
    `autorelease: pending` label and keeps a tag that exists. If that creates no release, put the
    label back on the merged release PR and rerun, or release the next patch version. Delete a
    second draft for the tag if one is left afterwards.
  - `release-please` failed and `package` ran: the tag was reported and only the refresh of the
    release PR failed, which the next `main` push repeats. If `package` or `publish` failed too,
    rerun that job on its own. **Re-run failed jobs** would also rerun Release Please, which then
    reports no tag, so both jobs would be skipped.
- If only `announce` failed, the packages are public and the draft is not. **Re-run failed jobs**
  publishes the draft without pushing again, unless `release-please` failed too; then rerun
  `announce` on its own.
- Publishing fails closed on a version the registry already has: NuGet refuses each package
  version it already has. The GitHub Release then stays a draft, so a release announces only
  what its own run published. Rerunning a version that already reached the registry fails by
  design.
- After a partial publish, for example when some NuGet packages were pushed before a failure,
  release the next patch version with a new release PR. If no releasable commit has merged
  since the tag, use the `Release-As` override. The partly published version keeps its tag
  and its draft GitHub Release; never move or delete a tag that a registry has accepted.
  Packages are pushed in file-name order, so a pushed package can depend on a sibling that
  was never pushed: unlist the partly published version's packages on NuGet.org so that new
  installs do not select it.
- If the run can no longer be rerun, release the next patch version in the same way. An existing tag
  cannot be published by hand.
- For a source failure in a tagged release, fix forward with a new version. Never overwrite a
  published version.
- Uploads are not an atomic transaction. After a partial or ambiguous result, inspect the
  registries against the exact version. Public install/restore can lag registry acceptance.

References: [GitHub environment setup](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments),
[NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing), and
[Release Please manifest options](https://github.com/googleapis/release-please/blob/main/docs/manifest-releaser.md).
