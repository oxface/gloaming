# Repository engineering

`eng/` holds repository tooling. Use the pinned Node.js and .NET SDK from the
repository root.

| Tooling                                                     | Responsibility                                                               | Entry points                                                                               |
| ----------------------------------------------------------- | ---------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------ |
| [Repository validation](repository/README.md)               | Check source references, Git hooks, workflow pins and test-suite membership. | `npm ci --prefix eng/repository --ignore-scripts`, `npm --prefix eng/repository run check` |
| [Package tooling](release/README.md)                        | Pack SDK candidates for the package smoke and release.                       | `dotnet pack @eng/release/pack.rsp --output .artifacts/packages`                           |
| [Nx](repository/README.md#nx-task-graph-and-test-selection) | Discover test projects, select affected tests and run repository targets.    | `npm ci --ignore-scripts`, `npm test`                                                      |

Library and application scenarios run through their native test projects. The
[PackageSmoke consumer](../tests/PackageSmoke/README.md) verifies the package boundary by
restoring every packed library through exact NuGet references. See the
[test map](../tests/README.md) and [development guide](../docs/development.md).

One [release workflow](../.github/workflows/release.yml) packs and publishes both the NuGet
packages and the npm skill package; [release operations](../docs/releases.md) describes it.
