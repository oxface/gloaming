# Repository engineering

`eng/` holds repository tooling. Use the pinned Node.js and .NET SDK from the
repository root.

| Tooling                                                   | Responsibility                                                           | Entry points                                                                                 |
| --------------------------------------------------------- | ------------------------------------------------------------------------ | -------------------------------------------------------------------------------------------- |
| [Repository validation](repository/README.md)             | Check source references, Git hooks and CI selection.                     | `npm ci --prefix eng/repository --ignore-scripts`, `npm --prefix eng/repository run check`   |
| [Package tooling](release/README.md)                      | Verify SDK-packed candidates through isolated consumers.                 | `dotnet pack @eng/release/pack.rsp`, `npm run verify:packages -- --feed DIRECTORY --version VERSION` |
| [Nx](repository/README.md#nx-task-graph-and-ci-selection) | Discover test projects, select affected work and run repository targets. | `npm ci --ignore-scripts`, `npm run check:nx`                                                |

Library and application scenarios run through their native test projects. The C#
consumers under `eng/release/consumers/` verify the package boundary by building
outside the checkout against exact NuGet references. The TypeScript commands
handle isolated consumer restore and verification. See the
[test map](../tests/README.md) and [development guide](../docs/development.md).

One [release workflow](../.github/workflows/release.yml) packs and publishes both the NuGet
packages and the npm skill package; [release operations](../docs/releases.md) describes it.
