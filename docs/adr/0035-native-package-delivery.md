# 0035: Native package delivery

Date: 2026-11-28. Status: Implemented. [ADR 0038](0038-publish-on-release-merge.md) supersedes
the post-merge NuGet qualification before tagging; native packaging, same-run artifact handoff
and the release run's smoke of the archives it packs remain in effect.
Its [2026-12-12 amendment](0038-publish-on-release-merge.md#amendment-2026-12-12-fail-closed-on-published-versions)
makes native duplicate handling fail closed: a version a registry already holds fails the run.

Use native .NET/npm packaging and registry commands, Release Please for tags and draft releases,
and GitHub Actions job dependencies and artifacts. Native project and package metadata own
versions and package selection. For publication, a read-only preparation job packs each released
component from its tag. An isolated publisher uses that run's artifact.

NuGet PackageSmoke runs on every ready PR and `main` push, and the release run runs it on the
archives it packs from the tag before publishing them. The npm preparation job likewise runs
the installer suite against the tarball it hands to the publisher.

Consumer proofs take a package directory and version. A temporary package folder supports
prepublication testing; it is not a persistent local distribution service. Keep actual
package dependency/CLR identity/compatibility assertions and owned fixtures. Do not require
custom source-set hashes, package-set receipts, remote-state reconciliation or accepted-evidence
bundles to publish the first version.

Use native duplicate handling and ordinary failed-job retries. NuGet duplicates do not prove
content equivalence, publication is not atomic, and symbol/registry indexing may lag. npm
publication is immutable by name/version. Inspect actual failures and add handling when needed.
These are repository delivery choices, not a new Gloaming runtime or consumer business policy.
See [release operations](../releases.md) and [authority isolation](0036-isolated-release-authority.md).

## Amendment 2026-12-08: one package smoke consumer

The per-capability consumer profiles and the TypeScript verifier that copied them outside the
checkout are removed. One [PackageSmoke consumer](../../tests/PackageSmoke/README.md) replaces
them: it restores every shipped package from the packed folder into a fresh NuGet cache through
source mapping, with no ProjectReferences, builds with warnings as errors and runs a DI
composition plus one PostgreSQL round trip. It still takes a package directory and version.
Per-package dependency-closure, README rendering, Source Link and symbol assertions are no
longer automated; capability behavior is proved by the owning library suites and Wholesale.
