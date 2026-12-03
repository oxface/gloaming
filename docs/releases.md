# Release operations

Gloaming publishes its .NET libraries together on NuGet. The optional
`@oxface/modular-monolith-patterns` package has its own version on npm. Each component
has its own changelog, tag and GitHub Release. Read [compatibility](compatibility.md)
and migration notes before upgrading, and retain exact versions and locks.

## From PR to publish

1. Merge ordinary PRs after fast CI passes. [Release Please](../.github/workflows/release-please.yml)
   updates the rolling release PR; it does not create tags or publish packages. Nightly and
   manual [Extended validation](../.github/workflows/extended-validation.yml) run independently.
2. When ready to release, review and squash-merge the Release Please PR after its required
   check passes. If GitHub holds the bot's CI, select **Approve workflows to run** on the PR.
   The merge selects the exact source commit; advancing `main` does not change that candidate.
3. In **Actions → Release**, check the **Require all release proofs** summary. The workflow
   runs full ordinary .NET and Wholesale runtime/browser tests, plus the package proofs for
   changed components, against that merge commit. Benchmarks are not release gates.
   Failed, missing or unexpectedly skipped proofs prevent approval, uploads and tags.
4. Use **Review deployments** on the same run to approve the `release` job. The publishers
   download the precise qualified artifacts by ID and verify their integrity; they do not rebuild.
   Only after all selected uploads succeed does the workflow tag the exact commit and create
   the GitHub releases. No manual SHA, version or tag selection is needed in the normal path.

Release Please updates the shared [manifest](../.release-please-manifest.json) and the
component's own version: `VersionPrefix` in [src/Directory.Build.props](../src/Directory.Build.props)
or the npm [package.json](../modular-monolith-patterns/package.json) and lockfile.
The grouped PR title names the release branch (`chore: release main`); the PR body lists
the selected component versions. One grouped PR can contain two different versions.
The .NET version marker preserves XML formatting and the independent CLR AssemblyVersion.
Before 1.0, features advance the minor version and compatible fixes advance the patch.
For a deliberate next version, use Release Please's `Release-As` override. The default GitHub
Actions token can open release PRs when allowed by repository settings. An optional
`RELEASE_PLEASE_TOKEN` can be configured separately from registry publishing credentials.

## Configure publishing before enabling it

Leave `RELEASE_PROMOTION_ENABLED` unset while configuring and piloting. Qualification can
still run, but approval cannot lead to publication while the flag is unset.

- Create the `release` environment, allow deployments from `main` only, and require the
  maintainer as reviewer. Disable admin bypass and allow the sole maintainer to approve
  their own run. Keep this environment free of registry credentials.
- Restrict both registry environments (`nuget`, `npm`) to the **`main` branch only**. Remove
  the old tag deployment policies; otherwise older tags still contain the legacy publish workflows.
- Bind trusted publishing to repository `oxface/gloaming`, workflow `qualify-release.yml`,
  and the respective `nuget` or `npm` environment. Keep `NUGET_USER` in the `nuget` environment.
  Confirm namespace authority. Use npm trusted publishing without the bootstrap token for the
  controlled cutover so a successful upload proves the OIDC binding.
- With the flag still unset, qualify a release merge and check the exact SHA, package artifact
  IDs, and that a red proof cannot reach approval or ship. Verify that old tagged workflows
  cannot use the registry environments. Read back the environment and registry settings before
  setting the repository Actions variable `RELEASE_PROMOTION_ENABLED` to `true`. Then retry the
  blocked approval job on the **same** qualified run and verify one controlled publication.

## Package proofs

The [NuGet preparation workflow](../.github/workflows/release.yml) packs the libraries
and symbols once, then exercises package-only consumers and Kafka recovery against those
archives. The [package guide](../eng/release/README.md) covers local proofs. The
[npm preparation workflow](../.github/workflows/release-skills.yml) similarly packs once
and runs the installer suite against the tarball it hands to the publisher. The release run
retains the qualification receipt and package artifacts for 30 days.

To install a selected published skill version, see the [guidance package](../modular-monolith-patterns/README.md).

## Failures and retries

- For a transient failure, rerun failed jobs on the original **Release** run. Once the artifacts
  are qualified, don't rerun all jobs: a new build is not the approved release. An artifact that
  can't be retrieved or verified prevents upload. If announce failed after upload, rerun announce
  on that run; it only accepts an existing tag when it already points to the qualified SHA.
- For a source failure, do not try to ship the same candidate. If neither registry accepted any
  uploads, revert the metadata-only release merge, remove its `autorelease: pending` label, and
  let Release Please propose fresh metadata after the fixes land. If needed, rerun **Release Please**
  on the revert or fix push. Never take a green job from another SHA or move a published tag.
- Uploads are not an atomic transaction. After a partial or ambiguous result, inspect the registries
  against the exact version and retained artifacts. Duplicate errors are not treated as proof of
  success. Resolve only with the original bytes, or fix forward with a new version. Tagging and
  announcement stay blocked until the selected upload jobs succeed; public install/restore can
  still lag registry acceptance.

References: [GitHub deployment protection](https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments),
[NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
[npm trusted publishers](https://docs.npmjs.com/trusted-publishers/), and
[Release Please version overrides](https://github.com/googleapis/release-please#how-do-i-change-the-version-number).
