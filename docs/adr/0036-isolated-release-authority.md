# 0036: Isolate release authority from consumer execution

Date: 2026-11-28. Status: Implemented. Release gating is amended by
[0038](0038-publish-on-release-merge.md).

A workflow step is not a credential boundary. Product consumer code or its transitive
dependencies can request an OIDC token whenever its job has that authority, even if an API
key was limited to another step.

Use separate runner jobs for preparation and registry publication.
Preparation jobs are read-only and receive no publishing environment or OIDC
permission. Native publishing jobs depend on successful preparation, download its artifact,
and use only the SDK/registry tools. NuGet receives its short-lived key immediately before
push; npm publishes the prepared tarball with lifecycle scripts disabled. Squash-merging the
green Release Please PR is the maintainer's publication authorization; its full validation
runs on the PR. Keep deployment ref restrictions on the publisher environments without a
second per-release review; see [release operations](../releases.md) for the branch policies.

The package smoke runs in a read-only preparation job against the archives packed from the
release tag, before the publisher job downloads them. Immediate
hosted smoke checks are not a release gate because registry validation and propagation are
asynchronous. A successful upload can precede public availability.

Native same-run artifact handoff supplies the required preparation seam. There is no custom
draft-release lookup, cross-run authority receipt or hosted-acceptance bundle. Preserve this
job separation when changing tool versions or commands. This establishes no public library
mechanism or application authorization policy.
