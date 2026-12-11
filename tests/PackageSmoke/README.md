# PackageSmoke

A package-only consumer of every shipped Gloaming library. It catches packaging failures that
source builds cannot: a library that did not pack, a broken dependency closure, a package that
does not restore or compile outside the repository, or a changed CLR `AssemblyVersion`.

The project has no ProjectReferences and stops MSBuild's ancestor search, so the repository's
build and central package settings do not apply. It references a package for each library
project under `src/Gloaming.*/`, at the exact version you select. Its [NuGet configuration](nuget.config)
maps `Gloaming.*` to `.artifacts/packages` only and everything else to NuGet.org.

The program checks that each restored Gloaming assembly keeps `AssemblyVersion` 1.0.0.0. For
every `InternalsVisibleTo` grant in those assemblies, it checks that the restored friend
package's nuspec depends on exactly the selected version of the granting package
([friend-coupled packages](../../docs/compatibility.md#friend-coupled-packages)). It then
composes a native DI container with the PostgreSQL outbox and its save validation, and
round-trips one outbox message through a temporary database that it creates and drops. It
calls `Gloaming.Json` directly to admit the payload before handing it to the message envelope.

## Run

[Pack the candidates](../../eng/release/README.md#prepare-package-candidates), then point
`GLOAMING_PACKAGE_TEST_CONNECTION_STRING` at a disposable PostgreSQL server with `CREATEDB`
authority and select the packed version. Use an empty NuGet packages folder so no package can
come from an earlier restore:

```sh
export GLOAMING_PACKAGE_TEST_CONNECTION_STRING='Host=localhost;Port=5432;Username=postgres;Password=postgres'
NUGET_PACKAGES="$(mktemp -d)" dotnet run --project tests/PackageSmoke/PackageSmoke.csproj \
  --configuration Release -p:GloamingPackageVersion="$(dotnet msbuild src/Version.props -getProperty:VersionPrefix)"
```

It prints `PASS package smoke` and exits with a non-zero status on any failure. The project is
excluded from the Nx graph and the solution; the
[NuGet package workflow](../../.github/workflows/nuget-packages.yml) runs it on the release PR.
