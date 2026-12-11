# 0038: Publish on release PR merge

Date: 2026-12-07. Status: Implemented.

The release flow ran the full suites twice: on the release PR, then again after its merge
before any tag existed. When the second run failed, Release Please kept the merged PR
`autorelease: pending` and stopped proposing releases. The source had already passed the
same proofs on the PR.

Run the full validation once, on the same-repository release PR: the ordinary native suite,
the Wholesale system/browser suite, the packed npm skill check and the NuGet package smoke. Merging that green PR is the publication decision. One `release.yml` workflow runs
Release Please on every `main` push. Release Please creates the tag immediately and a draft
GitHub Release (`draft` with `force-tag-creation`). The same run packs each released component
from its tag, publishes it with trusted publishing and then publishes the draft. A published
GitHub Release therefore means its registry accepted the version.

Tagging before upload keeps Release Please consistent when an upload fails. Recovery reruns
the failed jobs or dispatches `release.yml` with the existing tag. Uploads skip versions the
registry already holds. Registries resolve versions, not Git tags, so a draft tag without a
package affects no consumer. Never move a tag or overwrite a published version; fix forward.

Packaging after the merge rebuilds from the tag. The archives cannot be the PR's bytes: Source
Link records the packed commit. Packaged README links use the release tag instead of a commit, so
a rebuild keeps them stable. Preparation and publication stay in separate jobs as in
[authority isolation](0036-isolated-release-authority.md). There is no per-release environment
approval; the release PR is the only review gate. This supersedes the post-merge NuGet
qualification in [0035](0035-native-package-delivery.md) and
[0036](0036-isolated-release-authority.md). The release run does not rerun NuGet PackageSmoke.
The npm preparation job still verifies the tarball it hands to the publisher.
This establishes no public library mechanism. See [release operations](../releases.md).
