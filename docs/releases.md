# Release operations

Gloaming publishes its .NET libraries together on NuGet. The optional
`@oxface/modular-monolith-patterns` package has its own version on npm. Each component
has its own changelog, tag and GitHub Release. Read [compatibility](compatibility.md)
and migration notes before upgrading, and retain exact versions and locks.

## From PR to publish

There is no manual publish workflow or per-release deployment approval. Squash-merging the
release PR authorizes publication, but only after that exact merge passes qualification.
[Configure publishing](#configure-publishing) before merging the first release PR.

1. Merge ordinary PRs after fast CI passes. [Update release PR (Release Please)](../.github/workflows/release-please.yml)
   refreshes the rolling release PR without creating tags or publishing packages.
2. Review the release PR and its proposed versions. If GitHub holds the bot's CI, select
   **Approve workflows to run** on the PR. This starts CI only; it does not approve publication.
   For the same-repository Release Please PR into `main`, **Repository integrity** requires the
   full ordinary .NET and Wholesale system/browser suites. Wait for it to pass on the current PR
   head, then squash-merge. The merge selects the exact source commit; advancing `main` does not
   change that candidate.
3. In **Actions → Qualify and publish releases** (workflow file: [`qualify-release.yml`](../.github/workflows/qualify-release.yml)),
   open the run for that merge and check the **Require all release proofs** summary. The workflow
   runs full ordinary .NET and Wholesale runtime/browser tests, plus the package proofs for
   changed components, against that merge commit. Benchmarks are not release gates.
   Failed, missing or unexpectedly skipped proofs prevent uploads and tags.
4. After qualification, **Check tags before publishing** rejects any existing tag for a selected
   version. The publishers then run automatically. They download the qualified artifacts by ID
   and verify their integrity; they do not rebuild. Only after all selected uploads succeed does
   the workflow tag the exact commit and create the GitHub releases. Verify registry readback,
   that the selected tags point to the qualified SHA, and that the PR is labeled
   `autorelease: tagged` instead of `autorelease: pending`.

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

## Configure publishing

1. In GitHub, open **Settings → Environments** and keep or create `release` for the preflight.
   It needs neither **Required reviewers** nor registry credentials.
2. For each of `release`, `nuget`, and `npm`, set **Deployment branches and tags** to
   **Selected branches and tags**, then add one rule: ref type **Branch**, name `main`.
   Remove the old **Tag** rules from `nuget` and `npm`: older tags still contain the legacy publisher.
   Keep the `NUGET_USER` variable in the `nuget` environment.
3. Update trusted publishing on both registries. In both, use GitHub owner `oxface`, repository
   `gloaming`, and workflow filename `qualify-release.yml` (not the Actions display name).
   - **NuGet.org → account menu → Trusted Publishing**: add the policy under the owner of the
     Gloaming packages and set environment `nuget`. Ensure the policy covers the packages being released
     and is active. Retire the old workflow binding.
   - **npmjs.com → `@oxface/modular-monolith-patterns` → Settings → Trusted Publisher**:
     set up GitHub Actions with environment `npm` and allow direct `npm publish`. Retire the old
     workflow binding. After the new binding is saved, remove `NPM_BOOTSTRAP_TOKEN` from the GitHub
     `npm` environment so the first upload proves trusted publishing instead of falling back to a token.

## Package proofs

The [NuGet preparation workflow](../.github/workflows/release.yml) packs the libraries
and symbols once, then exercises package-only consumers and Kafka recovery against those
archives. The [package guide](../eng/release/README.md) covers local proofs. The
[npm preparation workflow](../.github/workflows/release-skills.yml) similarly packs once
and runs the installer suite against the tarball it hands to the publisher. The release run
retains the qualification receipt and package artifacts for 30 days.

To install a selected published skill version, see the [guidance package](../modular-monolith-patterns/README.md).

## Failures and retries

- For a transient failure, rerun failed jobs on the original qualification run. Once the artifacts
  are qualified, don't rerun all jobs: a new build is not the approved release. An artifact that
  can't be retrieved or verified prevents upload. If announce failed after upload, rerun announce
  on that run; it only accepts an existing tag when it already points to the qualified SHA.
- For a source failure, do not try to ship the same candidate. Confirm that neither registry
  accepted any selected version and that no matching tags or GitHub releases exist. Revert
  only the unpublished release metadata in a reviewed PR. Once the revert and fixes land,
  remove the stale `autorelease: pending` label without marking the old PR tagged. If needed,
  rerun **Update release PR (Release Please)** on the current `main` push. Verify the fresh
  proposal's versions and notes. Never reuse a green job from another SHA or move a published tag.
- Uploads are not an atomic transaction. After a partial or ambiguous result, inspect the registries
  against the exact version and retained artifacts. Duplicate errors are not treated as proof of
  success. Resolve only with the original bytes, or fix forward with a new version. Tagging and
  announcement stay blocked until the selected upload jobs succeed; public install/restore can
  still lag registry acceptance.

References: [GitHub environment setup](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments),
[NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
[npm trusted publishers](https://docs.npmjs.com/trusted-publishers/), and
[Release Please version overrides](https://github.com/googleapis/release-please#how-do-i-change-the-version-number).
