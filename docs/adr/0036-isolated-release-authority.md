# 0036: Isolate release authority from consumer execution

Date: 2026-11-28. Status: implemented for owner review.

A workflow step is not a credential boundary. Product consumer code or its transitive
dependencies can request an OIDC token whenever its job has that authority, even if an API
key was limited to another step.

Use separate runner jobs for preparation, registry publication and hosted consumer execution.
Preparation and hosted jobs are read-only and receive no publishing environment or OIDC
permission. Native publishing jobs depend on successful preparation, download its artifact,
and use only the SDK/registry tools. NuGet receives its short-lived key immediately before
push; npm publishes the prepared tarball with lifecycle scripts disabled. Environment review
and tag restrictions are owner configuration.

Native same-run artifact handoff supplies the required preparation seam. There is no custom
draft-release lookup, cross-run authority receipt or hosted-acceptance bundle. Preserve this
job separation when changing tool versions or commands. This establishes no public library
mechanism or application authorization policy.
