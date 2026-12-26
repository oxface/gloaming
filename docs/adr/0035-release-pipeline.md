# 0035: Release pipeline

Date: 2026-11-28. Status: Implemented.

## Context

Gloaming publishes its libraries together on NuGet, with one version, one tag and one GitHub Release for each
release. The pipeline has to publish what the maintainer reviewed, let Release Please propose the next release
when a step fails, and keep consumer code away from the publishing identity, without a distribution protocol
of its own.

- A workflow step is no credential boundary. Consumer code or one of its dependencies can request an OIDC
  token whenever its job may, even if an API key is limited to another step.
- Running the full suites again after the release pull request merges, before a tag exists, proves nothing
  new: the source has passed them on the pull request. When that second run fails, Release Please keeps the
  merged pull request `autorelease: pending` and stops proposing releases.
- A version on NuGet.org can't be replaced or deleted, only unlisted.

## Decision

The .NET SDK packs and pushes, Release Please owns versions, changelog, tags and draft releases, and GitHub
Actions connects them with jobs and artifacts. The version stands in one place
([0037](0037-pre-1.0-distribution.md)).

### Validate once, on the release PR

The release pull request runs what every pull request runs: every suite, and the pack with the package smoke
([0039](0039-test-suites-and-ci-layers.md)). Squash-merging it is the maintainer's decision to release, after
confirming that the successful run validated the current `main` and the current head
([how](../releases.md#from-pr-to-publish)). Publication doesn't wait for the validation of the merge commit
on `main`.

The maintainer approves each release once more, after the pack and the smoke and before anything is
published. Publication can't be undone, so the last step before it is a person's. Without that approval,
merging the pull request would publish new archives, packed after the merge.

### Tag, pack, smoke, publish, announce

One workflow in this repository, [`release.yml`](../../.github/workflows/release.yml), holds the whole
release. It is not shared: only Gloaming ships packages, and NuGet's trusted publishing accepts only a
publishing job in this repository's own workflow file. The order has reasons:

- **The tag comes before the upload,** together with a draft GitHub Release (`draft` with `force-tag-creation`
  in the [Release Please config](../../release-please-config.json), because GitHub creates no tag for a draft).
  When a later step fails, they stay and don't stall Release Please. Registries resolve versions and not Git
  tags, so a tag without a package affects no consumer.
- **The GitHub Release is published last,** after the registry accepted the upload. A published one therefore
  means that its registry accepted the version, and it names only what its own run published.
- **The packages are built from the tag** and aren't the bytes of the pull request, because Source Link
  records the packed commit. The links in packaged READMEs use the release tag instead of a commit, so a
  rebuild keeps them stable.

### Separate preparation and publication

Packing and the smoke run in a job without a publishing environment or OIDC permission. The publisher runs
on a runner of its own after they succeeded, takes the archives of the same run as an artifact, and runs only
SDK and registry tools. A last job, again without the environment and the OIDC permission, publishes the
GitHub Release, so that each job holds only the permission that it uses. The artifact is the only seam
between preparation and publication, and this separation stays when tools or commands change. The settings
are in [configure publishing](../releases.md#configure-publishing).

### Fail closed on a published version

The publisher doesn't skip a version that NuGet already holds. NuGet's refusal fails the run, and the GitHub
Release stays a draft. A failed job is rerun in the same run. An existing tag is never published by hand:
when a rerun can't complete the release, as after a partial publish, the next patch version follows, and the
version left behind keeps its tag and its draft. A tag is never moved and a published version never
overwritten ([failures and retries](../releases.md#failures-and-retries)).

### Rejected

- Validating the merged release again before tagging: it repeats proofs that the pull request already has,
  and stalls Release Please when it fails.
- Skipping versions that the registry already holds: a duplicate doesn't prove that the served content
  matches the tag. Comparing the served content was judged too complex for the guarantee.
- Publishing an existing tag by hand: it needs checks of the tag of its own, for a case that a rerun or the
  next patch version covers.
- Custom hashes of sources, receipts for sets of packages, reconciliation with remote state, bundles of
  accepted evidence or hosted acceptance, lookups of draft releases and receipts of authority across runs.
- An immediate smoke check against the registry as a gate: validation and propagation there are asynchronous,
  so a successful upload can precede public availability.

## Consequences and limits

- Publication is not atomic, and the registry can index packages and symbols later than it accepts them. A
  failure leaves state to inspect against the exact version. Handling is added when actual failures need it.
- The [smoke](../../tests/PackageSmoke/README.md) restores and compiles against every shipped package and runs
  nothing. No automated check covers the dependency closure of a single package, the rendering of READMEs,
  Source Link, the content of symbols, whether each symbols package exists, or whether another package was
  packed.
- Behavior is proved by the library suites and Wholesale, and the assembly version by the test that
  [0033](0033-compatible-library-assembly-identities.md) names.
