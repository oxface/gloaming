# 0038: Publish on release PR merge

Date: 2026-12-07. Status: Implemented. The
[2026-12-12 amendment](#amendment-2026-12-12-fail-closed-on-published-versions) replaces
skipping already-published versions and recovery with the existing tag after a partial publish.

The release flow ran the full suites twice: on the release PR, then again after its merge
before any tag existed. When the second run failed, Release Please kept the merged PR
`autorelease: pending` and stopped proposing releases. The source had already passed the
same proofs on the PR.

Validate once, on the same-repository release PR: every check an ordinary PR runs, including
the native suites, the packed npm skill check and the NuGet package smoke, plus the Wholesale
system/browser suite. Merging that green PR is the publication decision. One `release.yml`
workflow runs Release Please on every `main` push. Release Please creates the tag immediately
and a draft GitHub Release (`draft` with `force-tag-creation`). The same run packs each
released component from its tag, runs the NuGet package smoke on those archives, publishes
them with trusted publishing and then publishes the draft. A published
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
qualification before tagging in [0035](0035-native-package-delivery.md) and
[0036](0036-isolated-release-authority.md). The release run smokes the NuGet archives it
publishes, as the npm preparation job verifies the tarball it hands to the publisher. A failed
smoke leaves the tag and a draft GitHub Release, the same state as a failed upload, so it
does not stall Release Please.
This establishes no public library mechanism. See [release operations](../releases.md).

## Amendment 2026-12-12: fail closed on published versions

Publication fails closed on a version a registry already holds. The release job pushes each
NuGet package without `--skip-duplicate`, so NuGet's refusal of an existing version fails the
run; the npm job fails when npm lists the version. The run then never publishes the draft, so
a published GitHub Release names only what its own run published. This replaces "Uploads skip
versions the registry already holds": a duplicate does not prove the served content matches the
tag, and comparing served content was judged too complex for the guarantee.

Rerunning the failed jobs completes a release only when those jobs uploaded nothing, and
dispatching `release.yml` with the existing tag completes only a tagged version that its
registry has not accepted. After a partial publish, such as some NuGet packages pushed before
a failure, release the next patch version; the partly published version keeps its tag and its
draft. npm provenance names the commit of the publishing run, so npm publishes only from a run
of the tag commit; once `main` has advanced, release a new version instead.
