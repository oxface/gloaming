# 0035: Release pipeline

Date: 2026-11-28. Status: Implemented.

## Context

Gloaming publishes its libraries together on NuGet, with one version, tag and GitHub Release
per release. The pipeline has to publish what the maintainer reviewed, keep Release Please able
to propose the next release when a step fails, keep consumer code away from publishing identity
and avoid a custom distribution protocol.

A workflow step is not a credential boundary. Product consumer code or its transitive
dependencies can request an OIDC token whenever its job has that authority, even if an API key
is limited to another step.

Running the full suites a second time after the release PR merges, before any tag exists, gains
no proof: the source already passed them on the PR. When that second run fails, Release Please
keeps the merged PR `autorelease: pending` and stops proposing releases.

## Decision

Use native .NET packaging and registry commands, Release Please for versions, changelog, tags
and draft releases, and GitHub Actions job dependencies and artifacts. Native project and
package metadata own versions and package selection; the version source is in
[pre-1.0 distribution](0037-pre-1.0-distribution.md). These are repository delivery choices.

### Validate once, on the release PR

The same-repository Release Please PR runs every check an ordinary PR runs, and every suite in
full rather than only the affected ones: Fast, Library and the Wholesale system/browser suite,
plus the NuGet pack with PackageSmoke; [test suites and CI layers](0039-test-suites-and-ci-layers.md)
owns the workflows and the required `ci / required` check. Squash-merging that green PR is the
maintainer's decision to release, after confirming that the successful run validated the
current `main` and the current PR head
([release operations](../releases.md#from-pr-to-publish)). Publication does not wait for
the merge commit's `main`-push validation. The `nuget` environment requires the maintainer's
approval for each release, after packing and the smoke and before anything is published. A
version on NuGet.org cannot be replaced or deleted, only unlisted, so the last step before
publication is a person's. Without that approval, merging the PR would publish new archives,
packed after the merge.

### Tag, pack, smoke, publish, announce

One workflow in this repository, [`release.yml`](../../.github/workflows/release.yml), holds the
whole release. It is not shared: only Gloaming ships packages, and NuGet's trusted publishing
accepts only a publishing job in this repository's own workflow file. It runs Release Please on every
`main` push. For a merged release PR, Release Please creates the tag immediately with a draft
GitHub Release (`draft` with `force-tag-creation` in the
[Release Please config](../../release-please-config.json)). The same run then:

1. checks that the tag is the merged release commit and packs the libraries from it with
   `dotnet pack`
   ([package candidates and smoke](../development.md#package-candidates-and-smoke));
2. builds the [PackageSmoke consumer](../../tests/PackageSmoke/README.md) from those archives, which
   fails unless every shipping package was packed at the tag's version;
3. publishes those archives to NuGet with trusted publishing, once the maintainer has approved;
4. publishes the draft GitHub Release, only after the registry upload succeeded.

A published GitHub Release therefore means its registry accepted the version, and it names
only what its own run published. Tagging before upload keeps Release Please consistent when a
later step fails: a failed smoke or upload leaves the tag and a draft GitHub Release, which does
not stall Release Please. Registries resolve versions, not Git tags, so a draft tag without a
package affects no consumer.

Packaging rebuilds from the tag, so the archives are not the PR's bytes: Source Link records
the packed commit. Packaged README links use the release tag, `gloaming-v<version>`, instead of
a commit, so a rebuild keeps them stable.

### Separate preparation and publication

Preparation and registry publication run in separate jobs on separate runners. Packing and the
smoke are read-only and receive no publishing environment or OIDC permission; the smoke runs before
the publisher downloads anything. The publisher depends on successful preparation, downloads that
run's artifact by its ID and runs only SDK and registry tools. NuGet receives its short-lived key
immediately before the push. The publisher's `nuget` environment restricts the deployment ref and
requires the maintainer's approval; the environment, trusted publishing policy and tag ruleset are
in [release operations](../releases.md#configure-publishing). A last job, without the environment or
OIDC permission, publishes the draft GitHub Release, so that each job holds only the permission it
uses. Native same-run artifact handoff is the only seam between preparation and publication;
preserve this job separation when changing tool versions or commands.

### Fail closed on a published version

The publisher pushes each NuGet package without `--skip-duplicate`, so NuGet's refusal of a
version it already holds fails the run and the GitHub Release stays a draft.

Packing runs whenever Release Please reported a tag, even when that job failed afterwards, while it
rebuilt the release PR. A failed job is rerun in the same run. That completes a release when nothing
was uploaded, or when every package was and only the draft remains. There is no manual publication
of an existing tag: when the run can no longer be rerun, when the tag is not the merged release
commit, or after a partial publish, such as some NuGet packages pushed before a failure, release the
next patch version; the version left behind keeps its tag and its draft. Never move a tag or
overwrite a published version; fix forward.
The operating steps are in [failures and retries](../releases.md#failures-and-retries).

### Rejected

- Validating the merged release again before tagging: it repeats proofs the PR already ran and
  stalls Release Please when it fails.
- Skipping versions the registry already holds: a duplicate does not prove the served content
  matches the tag. Comparing served content was judged too complex for the guarantee.
- Publishing an existing tag by hand: it needs its own checks of the tag, for a case that a rerun or
  the next patch version already covers.
- Custom source-set hashes, package-set receipts, remote-state reconciliation, accepted-evidence
  bundles, draft-release lookups, cross-run authority receipts or hosted-acceptance bundles.
- Immediate hosted smoke checks as a release gate: registry validation and propagation are
  asynchronous, so a successful upload can precede public availability.

## Consequences and limits

Publication is not atomic, and symbol and registry indexing can lag acceptance. A failure
leaves state to inspect against the exact version; add handling when actual failures need it.
A temporary package folder supports prepublication testing; it is not a persistent local
distribution service, and local packing certifies no published release
([package candidates and smoke](../development.md#package-candidates-and-smoke)).

PackageSmoke restores every shipped package at one selected version from the packed folder
into its own emptied packages folder, with no ProjectReferences, and compiles against them with
warnings as errors. It runs nothing. Per-package dependency-closure, README-rendering, Source Link
and symbol-content assertions are not automated, and nothing checks that each symbols package
exists or that no other package was packed. Capability behavior is proved by the owning library
suites and Wholesale, and the assembly identity check is in
[compatible library assembly identities](0033-compatible-library-assembly-identities.md).

This establishes no public library mechanism, Gloaming runtime, consumer business policy or
application authorization policy.
