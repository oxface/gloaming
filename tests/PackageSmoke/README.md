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
NuGet cache nor an earlier run can stand in for a missing archive. One thing still can: a folder
named by the environment variable `NUGET_FALLBACK_PACKAGES`, which the NuGet configuration cannot
clear. Leave it unset; the CI and release workflows do not set it.

[`Consumer.cs`](Consumer.cs) registers the PostgreSQL outbox and builds a message from a payload
that `Gloaming.Json` admitted, without EF.

## Run

`npm run package` packs the libraries and then builds this project
([package candidates and smoke](../../docs/development.md#package-candidates-and-smoke)). Against archives that are already packed:

```sh
dotnet build tests/PackageSmoke --no-incremental
```

`--no-incremental` makes it compile even when an earlier build looks up to date.

Add `-p:GloamingPackageVersion=VERSION` to require another version, as the release run does with
the version of its tag. A missing package fails the restore with `NU1101`, a version that was not
packed with `NU1102`. The project is excluded from the Nx graph and the solution.
