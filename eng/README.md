# Repository engineering

`eng/` holds repository tooling. Use the pinned Node.js and .NET SDK from the
repository root.

| Tooling | Responsibility | Entry points |
| --- | --- | --- |
| [Repository tooling](repository/README.md) | The commands CI calls, Markdown links, Git hooks, image pins and test-suite membership. | `npm ci --prefix eng/repository --ignore-scripts`, `npm --prefix eng/repository run check` |
| [Packing](../docs/development.md#package-candidates-and-smoke) | The SDK's own commands: pack every library, then build the package smoke consumer. | `npm run package` |
| [Nx](repository/README.md#nx-task-graph-and-test-selection) | Discover and run test projects and repository targets. | `npm ci --ignore-scripts`, `npm test` |

Library and application scenarios run through their native test projects. The
[PackageSmoke consumer](../tests/PackageSmoke/README.md) verifies the package boundary by
restoring every packed library through exact NuGet references. See the
[test map](../tests/README.md) and [development guide](../docs/development.md), whose
[CI section](../docs/development.md#ci) describes what runs when.

One [release workflow](../.github/workflows/release.yml) packs and publishes the NuGet
packages; [release operations](../docs/releases.md) describes it.
