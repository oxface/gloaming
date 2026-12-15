# Package tooling

The .NET SDK builds Gloaming packages; GitHub Actions and native registry commands publish them.
This directory holds the shared pack arguments and [`release.sh`](release.sh), which the
[release workflow](../../.github/workflows/release.yml) runs to select the release tags it
publishes and to publish their draft GitHub Releases; its tests are in
[`release.test.ts`](../repository/release.test.ts). It does not operate a local publishing
service or define a release-manifest protocol.

## Prepare package candidates

From the repository root, using the pinned .NET SDK:

```sh
dotnet pack @eng/release/pack.rsp --output .artifacts/packages
```

Projects are not packable by default ([`Directory.Build.props`](../../Directory.Build.props)).
[`src/Directory.Build.props`](../../src/Directory.Build.props) opts in each project under `src/`
whose name starts with `Gloaming.`; test, sample, benchmark and support projects need no
setting. A library added to the solution under
`src/Gloaming.<Family>/Gloaming.<Package>/` with a matching `Gloaming.<Package>.csproj`
(such as [`Gloaming.Json`](../../src/Gloaming.Json/README.md)) joins the same NuGet train
and is discovered by PackageSmoke without a separate Release Please component. Its project file
sets the package's capability-specific `Description` and `PackageTags`; the build fails without
them. The committed
`VersionPrefix` in [src/Version.props](../../src/Version.props) supplies the package version.
Packaged README links resolve against the version's release tag, `gloaming-v<VersionPrefix>`;
set `GloamingReadmeRef` to override that Git ref.
The README rendering target stays repository-only; it is not shipped as consumer build tooling.

The folder contains ordinary `.nupkg` and `.snupkg` files. Use a new or empty candidate folder
when changing versions. Local packing may use uncommitted inputs; it does not certify a
published release or prove those inputs exist at its recorded Git revision.

## Smoke-test the candidates

The [PackageSmoke consumer](../../tests/PackageSmoke/README.md) restores every packed library
from `.artifacts/packages` into a fresh NuGet cache, builds with warnings as errors and runs a
small PostgreSQL round trip.

## CI

The [reusable NuGet package workflow](../../.github/workflows/nuget-packages.yml) packs
candidates once, fails unless the pack produced exactly each
`src/Gloaming.<Family>/Gloaming.<Package>` package and its symbols at the committed version,
and runs PackageSmoke against those archives on every ready PR and `main` push. After the
release PR merges, the release workflow packs the tag again, runs PackageSmoke on those
archives, and an isolated publisher executes
`dotnet nuget push`. See [release operations](../../docs/releases.md) for Release Please,
registry identities, npm publication and ordinary retry behavior.
