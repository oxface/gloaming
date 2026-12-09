# 0035: Native package delivery

Date: 2026-11-28. Status: Implemented. Native packaging and same-run artifact handoff remain
in effect.

Release Please again owns tags and draft releases; see
[publish on release PR merge](0038-publish-on-release-merge.md) and
[release operations](../releases.md) for the current flow.

Use native .NET/npm packaging and registry commands, Release Please's release lifecycle,
and GitHub Actions job dependencies/artifacts. The native project/package metadata owns
versions and package selection. A read-only preparation job packs once and executes relevant
consumers against those archives; an isolated protected publisher consumes the resulting
same-run artifact. In the original flow, Release Please owned tags, releases and label transitions.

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
