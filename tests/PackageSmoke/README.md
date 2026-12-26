# PackageSmoke

A package-only consumer of every shipped Gloaming library. It catches packaging failures that
source builds cannot: a library that did not pack, a broken dependency closure, or a package that
does not restore or compile outside the repository. Building it is the whole check; nothing runs.

The project has no ProjectReferences and stops MSBuild's ancestor search, so the repository's
build and central package settings do not apply. It references a package for each library project
under `src/Gloaming.*/`, at exactly the version in [`src/Version.props`](../../src/Version.props).
Its [NuGet configuration](nuget.config) maps `Gloaming.*` to `.artifacts/packages` only and
everything else to NuGet.org. It restores into its own packages folder,
`.artifacts/package-smoke`, and empties that folder before each restore, so neither the machine's
NuGet cache nor an earlier run stands in for a missing archive by default. Environment variables
that redirect the restore still can, such as `NUGET_FALLBACK_PACKAGES`. Leave them unset, as the CI
and release workflows do.

[`Consumer.cs`](Consumer.cs) registers the PostgreSQL outbox and builds a message from a payload
that `Gloaming.Json` admitted, without EF.

## Run

`npm run package` packs the libraries and then builds this project.
[Package candidates and smoke](../../docs/development.md#package-candidates-and-smoke) has its two
commands; run the second alone against archives that are already packed, with
`-p:GloamingPackageVersion=VERSION` to require another version. A missing package fails the restore
with `NU1101`, a version that was not packed with `NU1102`. The project is excluded from the Nx
graph and the solution.
