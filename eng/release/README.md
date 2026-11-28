# Packages and adoption verification

`eng/release/` owns NuGet snapshot/release preparation, package-adoption proofs and hosted verification.
The retained C# consumers run against the packed libraries. The
[test map](../../tests/README.md) covers the separate .NET suites.

## Everyday local packages

Requires the pinned .NET 10 SDK and Node 24.21+ in the 24.x line. No database or
NuGet account is needed. From the repository root:

```sh
npm --prefix eng/release run pack
# Or use a persistent feed shared with another checkout:
npm --prefix eng/release run pack -- --output /absolute/path/to/gloaming-feed
```

The pack-only command uses Node built-ins and needs no npm dependency installation.
The default feed is `.artifacts/local-feed` in this checkout. Relative `--output`
paths resolve from the repository root, including when npm runs in `eng/release`.
`--help` shows usage. `DOTNET_HOST_PATH` can select the `dotnet` executable.

By default each invocation packs all Gloaming library projects and matching portable symbol archives in Release at one new version
such as `1.0.0-local.1792700000000.g0123abcd`. Both the package version and internal
Gloaming dependency minima use that snapshot; exact consumer pins and locks select one reviewed train. No sample/template projects are
packed. All packages build in temporary output before being copied to the feed;
a build failure leaves existing feed snapshots unchanged. Existing archives are
never overwritten. Ordinary copy failures remove files copied by that attempt;
an interrupted copy can leave an incomplete version, so consume only a snapshot
whose completion was reported. Successful output includes the feed, version and
`gloaming.<version>.json` listing the packages, symbol archives, hashes, full source revision, source-input hash and clean/dirty status.

The command does not run tests, start services, publish remotely, modify NuGet
configuration or change the Git index. It uses normal SDK restore/build output
under each project's `obj`/`bin`. NuGet.org access may still be needed for
third-party dependencies and vulnerability data; local Gloaming distribution does
not make a clean restore fully offline.

### Distribution boundary

Default packing supplies local development snapshots. The explicit release path below requires clean committed inputs. Preserve the exact
archives and reported snapshot for a consumer's pinned version; rerunning default packing creates
a different version. Repacking a fixed source/version is not a supported byte-reproducibility
guarantee: archive metadata can change locked-restore hashes despite equal entry contents.

A consumer can retain a completed snapshot as a versioned artifact without operating a hosted
feed. Record the source revision, package set, archive hashes and retrieval/access instructions,
then prove locked restore from an initially empty package cache. Retain earlier archives for as long as consumers depend on them.

### Consume from another repository

Add a `NuGet.Config` to the consuming repository. This example assumes sibling
application and `gloaming` checkouts; replace the local source with the feed
path printed by the command when your layout differs. Relative source paths are
resolved from the configuration file. Retain any other feeds that application
actually requires.

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="gloaming-local" value="../gloaming/.artifacts/local-feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="gloaming-local">
      <package pattern="Gloaming.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

Select only the package roots the application needs. Replace the example version
with the newly printed version, including its exact-version brackets:

```xml
<PackageReference Include="Gloaming.Messaging.EntityFrameworkCore.Postgres"
                  Version="[1.0.0-local.1792700000000.g0123abcd]" />
```

Then run normal `dotnet restore` and build/run the consumer. An application using
central package management puts the version in its `PackageVersion` entry instead.
Update its selected Gloaming roots together when taking a new snapshot. Transitive
Gloaming packages restore from the same feed; the more specific `Gloaming.*` mapping
wins over `*`.

Always take a new version after changing the libraries. Overwriting an existing
version can leave a consumer using extracted global-cache bytes. `--force` and
`--no-http-cache` do not evict those packages, and changing only SemVer `+metadata`
does not create a distinct NuGet identity. No cache clearing is needed for a new
snapshot version. A temporary `ProjectReference` can shorten cross-repository
co-development, followed by a package-based adoption check.

References: [local feeds](https://learn.microsoft.com/en-us/nuget/hosting-packages/local-feeds),
[source mapping](https://learn.microsoft.com/en-us/nuget/consume-packages/package-source-mapping),
[cache behavior](https://learn.microsoft.com/en-us/nuget/consume-packages/managing-the-global-packages-and-cache-folders)
and [version normalization](https://learn.microsoft.com/en-us/nuget/concepts/package-versioning#normalized-version-numbers).

## Native relational complex ownership

The `relational-ownership` profile independently selects the base ownership package and Npgsql,
then runs the [native consumer](../../src/Gloaming.Persistence/tests/Fixtures/RelationalOwnership/README.md)
outside the checkout. Required, nested and optional inline values coexist with JSON. It proves
both registration orders and native save paths, complex-only tracking with automatic detection
disabled, tenant isolation, detached concurrency refusal and rollback. Its additional native
value-shape journey compares DDL and exercises required/nullable record structs, primitive
arrays/lists, primitive JSON collections, converted payload leaves and optional discriminator
markers. Locked restore repeats
into a second empty cache. Exact archives, lock, sources and source-mapped config are retained
under `.artifacts/package-adoption/<version>/relational-ownership-consumer` alongside the full
snapshot and JSON compatibility proof. Applications keep native mappings and own migration
review; no additional guard registration, serializer or save path is required.

## Native JSON ownership

The `json-ownership` profile independently selects the base ownership package and Npgsql,
configures native EF complex JSON values/collections, and exercises sync/async changes after
reload, optional values, string enums, tenant isolation/concurrency and rollback. It repeats
locked restore into a second empty cache. Exact archives, lock, consumer sources and source-mapped
config are retained under `.artifacts/package-adoption/<version>/json-ownership-consumer`.
The [consumer contract](../../src/Gloaming.Persistence/tests/Fixtures/JsonOwnership/README.md)
records native CLR-shape limitations; this is not an application data migration.

## Typed evaluations

Two independent consumer profiles select `Gloaming.Evaluations`: ordinary typed functions
without MAF, and the document-title set against native workflows with/without agents plus
recorded output scoring. The latter repeats locked restore into a second initially empty
cache and executes only scripted chat clients. Its library closure has no MAF/EF/provider
dependency; the workflow consumer explicitly selects its native framework/reporting packages.
No credentials or live model calls are needed for these profiles. The full command still
requires PostgreSQL for the other retained adoption profiles.

## Native agent persistence

The full package proof includes an independent document-editor consumer compiled against the
four optional agent/conversation archives, with zero Gloaming source ProjectReferences.
It reconstructs native graph/agent/context/store across start, refine and acceptance against
PostgreSQL; acceptance makes no model call. Additional profiles restore/compile each package
independently, checking that transcript storage remains MAF-free, history remains workflow-free,
and native lifecycle helpers remain EF-free. The package cache starts empty.
The native workflow profile also reconstructs a consumer-owned review graph directly with MAF,
including branch selection, accept/discard without provider calls, failure and cancellation.
It adds no public graph builder or decision abstraction. The agent profile also reads a
[retained MAF 1.26 history fixture](../../src/Gloaming.Agents/tests/Fixtures/RetainedHistory/README.md)
written with the consumed old archives, selecting its original head rather than an abandoned
later row and rejecting a foreign-partition reference before inference.

Run the full command below with `GLOAMING_PACKAGE_TEST_CONNECTION_STRING` pointing at a
disposable provisioning server. The native consumer creates/drops its own random database.
Its locked-restore proof retains the generated dependency lock and verifies a second empty
cache against the same exact archives. Retained manifests/logs identify the local package
version and hashes; they are the adoption handoff, not hosted-feed publication.

## Full package adoption proof

Use the pinned SDK and Node.js with a disposable PostgreSQL server. Set
`GLOAMING_PACKAGE_TEST_CONNECTION_STRING` to a role with `CREATEDB` and
`CREATEROLE` authority, or use a disposable superuser. Profiles create their
own databases and, where needed, a restricted runtime login. They remove that
scratch state on exit. `DOTNET_HOST_PATH` can select the SDK executable.

```sh
dotnet tool restore
npm ci --prefix eng/release --ignore-scripts
npm --prefix eng/release run check
npm run verify:packages
```

`check` runs TypeScript, Prettier, CSharpier and the tooling tests. Repository
integrity runs it when either package proof is selected. `verify` defaults to packing a new
snapshot and validates package metadata, assemblies, XML documentation, README
bytes and internal dependencies. The native
[MSBuild targets](../../src/Directory.Build.targets) render README links during
packing, including when the pack uses existing build outputs.

The [verification profiles](verify.ts) restore and run external C# consumers. Their
owning source records the detailed assertions and supported limits.

| Boundary                                     | Examples                                                                                                                                                                                                                                         |
| -------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Package selection and public interfaces      | [Core contexts](consumers/Core.cs), [native HTTP establishment](consumers/HttpEstablishment.cs), [event storage](consumers/EventStorage.cs), [event reactions](consumers/EventReactions.cs), all-package composition.                            |
| Native PostgreSQL composition and deployment | [Ownership and audit](consumers/Postgres.cs), [restricted runtime credentials](consumers/RowSecurity.cs), [finite intents](consumers/DueIntents.cs), [committed feed](consumers/EventFeed.cs), [command receipts](consumers/CommandReceipts.cs). |
| Optional dependencies and relevant recovery  | [Hosting](consumers/Hosting.cs), [saved continuations](consumers/Workflows.cs), [native agent persistence](consumers/AgentPersistence.cs), [typed evaluations](consumers/Evaluations.cs).                                                        |

Both verification commands share [package-proof.ts](package-proof.ts). It validates
the completed snapshot, uses the pinned SDK, configures source mapping and restores
into an empty package cache. Each profile checks its exact Gloaming version and
dependency closure, its feed provenance and the absence of source project references.
The independent .NET suites cover library contracts and the application scenarios
described in the [test map](../../tests/README.md).

The printed temporary directory holds the generated consumers, archives, redacted
logs and a manifest with archive SHA-256 values and selected package closures.
The successful run also retains the completed feed and selected example consumers
under `.artifacts/package-adoption/<version>/`. NuGet can reach nuget.org to
restore third-party dependencies and vulnerability data.

## Native Kafka package profile

Run the independently selected native transport proof with the same SDK/Node requirements
and a Docker-compatible engine (Linux x64 is the tested topology):

```sh
npm run verify:kafka
```

No database/broker connection or external account is required. Testcontainers creates Kafka
4.3.1 and PostgreSQL 18.6 from pinned image digests, allocates loopback ports and checks
provider readiness. The runner restarts only its owned broker and disposes its containers
and anonymous volumes on ordinary success or failure. See the
[consumer guide](consumers/Kafka/README.md) for rootless Podman configuration.
The [native proxy suite](tests/KafkaProxy.Tests.csproj) compiles the same proxy source
and checks TCP resets, cancellation during connection setup, relay faults and remapped ports.
It uses loopback sockets and runs as an ordinary Nx test. Run it directly with:

```sh
dotnet test --project eng/release/tests/KafkaProxy.Tests.csproj
```

It never skips unavailable infrastructure. Image/NuGet network access may be needed.
The resource reaper provides cleanup on abrupt process exit when the engine supports it.
The printed directory and log identify the uniquely named proof resources.

This command packs a new snapshot with the same pack-only tool, builds the
[retained Kafka consumer](consumers/Kafka/README.md) outside the checkout and restores its four
Gloaming packages from a source-mapped feed into a fresh isolated cache, with zero
ProjectReferences. The transport uses Confluent.Kafka 2.16.0 and native DI. The disposable
fixture uses Testcontainers for .NET at the repository's existing pin.

The [public recipe](../../modular-monolith-patterns/kafka.md) describes the actual protocol and
limits. Provider/process scenarios include native broker acceptance with lost acknowledgements,
process death before outbox completion and around intake commit, local effect rollback,
retained-content conflicts, durable poison disposition, live classic-group ownership loss,
broker restart, cancellation/native close and an owned literal v1 reader. The database
uncertainty probe uses a native post-commit observer, not PostgreSQL wire interception.

The printed temporary directory retains archive/source hashes, exact package closure,
redacted execution.log, results.json, manifest.json and separate cleanup.json. No credentials
are written to configuration files. The index and staged snapshot are checked before/after.
Source hashes describe the copied inputs used for compilation; a successful manifest is written
only after native outcomes, cleanup and index preservation pass.
The command does not publish remotely, stage files or modify a consuming application.
PostgreSQL is the external service required by the ordinary `verify` command.

## Explicit immutable releases

The [compatibility contract](../../docs/compatibility.md) and [change notes](changes.md)
state supported dependencies and consumer migration obligations. Confirm NuGet ownership and
version availability before selecting a release version. Set `GLOAMING_RELEASE_VERSION` to
that approved SemVer, without build metadata; no particular rc/stable number is reserved by
this guide. The repository release inventory is all 29 libraries; Umbrine's selected 13 roots
resolve to only 16 of them and do not select the other optional families.

```sh
npm --prefix eng/release run publish:check -- --version "$GLOAMING_RELEASE_VERSION"
npm --prefix eng/release run pack -- --version "$GLOAMING_RELEASE_VERSION" --output .artifacts/release/feed
npm --prefix eng/release run verify -- --manifest ".artifacts/release/feed/gloaming.$GLOAMING_RELEASE_VERSION.json" --output .artifacts/release/proof
```

Explicit packing rejects staged, unstaged and untracked source changes. Source revision and
input bytes must remain unchanged throughout packing. The version's archives and manifest
are never overwritten. Both `.nupkg` and `.snupkg` archives are hashed. Package metadata and
README links use the canonical repository and exact revision; the verifier reads actual CLR
binding/informational identities, canonical Source Link and matching portable PDBs. Local
snapshots may include dirty inputs and remain development evidence.

`verify --manifest` copies and verifies the exact selected archives; it never calls pack.
Use the source checkout recorded by the manifest, with identical source inputs. Verification
requires the PostgreSQL connection described above and runs the full consumer profiles.
Use a new `--output` directory for each proof; repeated proofs do not replace earlier receipts.
The receipt binds the exact input manifest hash, package hashes, source identity and executed
profiles. Archive paths resolve relative to the manifest, so a retained set can move between
jobs or hosts. Persistent feeds may also contain other versions.

This versioned manifest includes symbols. Older development feeds remain ordinary NuGet
feeds, but cannot be certified by fabricating a new manifest or repacking an old version.
Keep their original evidence and use the recorded source/tooling when examining them.

### Hosted release workflow

Run [Release packages](../../.github/workflows/release.yml) manually from the owner-approved
`gloaming-vVERSION` source tag, selecting that exact version. Committing, tagging and pushing
still require the repository owner's normal review. Preparation checks public version
availability and prior retained artifacts, packs once, verifies those archives, and attaches
an immutable package set and proof receipt to a draft GitHub release. A later preparation run
or retry cannot silently repack that version. Build failures require inspection; keep any
already produced archives and choose a fresh version when source changes are necessary.

To publish a successful preparation later, dispatch the same source tag/version with
`prepared-run-id` set to that successful workflow run ID and `publish` enabled. Preparation
is skipped: the job downloads that run's exact artifact and validates the manifest/proof
and source identity before requesting credentials. Leaving the run ID empty can prepare
and publish in one dispatch. A preparation retry never silently creates replacement bytes.

With `publish` enabled, the `nuget` environment job downloads the prepared artifact, obtains
a short-lived publishing key, validates the manifest/proof binding and uploads those archives
without a build. Configure repository/environment variable `NUGET_USER`, the package-owning
account or organization, and its NuGet Trusted Publishing policy for `oxface/gloaming`,
workflow `release.yml`, environment `nuget`. Ownership and policy setup are account operations;
a public version-availability check cannot establish them. See
[NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing).

The publishing command refuses hosted version collisions and does not use `--skip-duplicate`.
NuGet publication is not an atomic multi-package transaction. On failure, a partial-upload
receipt identifies completed pushes; preserve the archives and inspect actual hosted state.
Do not repack or overwrite completed versions, and do not interpret a partial train as a
successful delivery. Repair infrastructure and verify existing hosted content before an
explicit recovery decision. The workflow does not automatically recover partial publication.

### Hosted acceptance and retained evidence

```sh
npm --prefix eng/release run verify:hosted -- --manifest ".artifacts/release/feed/gloaming.$GLOAMING_RELEASE_VERSION.json" --output .artifacts/release/hosted
```

Hosted verification waits up to ten minutes for indexing (`--wait-seconds` accepts 0..1800).
It creates an external consumer selecting the reviewed Umbrine roots, restores the exact
16-package closure from nuget.org into an empty package cache, generates its locks, repeats
locked restore into another empty cache, and executes its native workflow fixture. It
requires no database, model account, source ProjectReferences, sibling checkout, local feed
fallback or Gloaming repository credentials. Generated and retained consumers include local MSBuild import guards so repository central
packages/build settings cannot leak into their compilation. Retained sources/configuration/locks
can be run independently; the application still owns its separate acceptance suites.

For each selected Gloaming package, native `dotnet nuget verify --all` verifies signatures.
Extracted package contents must match the retained upload archive, excluding only
`.signature.p7s`; hosted and upload ZIP hashes are recorded separately because repository
signing can change bytes. The hosted receipt records source revision, both restores, archive
hashes and signature/content results. See
[NuGet signature verification](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-verify).

Only after hosted acceptance does the workflow publish the draft GitHub release, retaining
upload archives, symbols, manifests, change notes, hosted receipt and runnable consumer files
as immutable release assets. Short-lived Actions artifacts additionally retain diagnostic
logs for 90 days. Preserve the release assets for consumer lifetime; the tooling refuses
replacement assets with different hashes. Local snapshot or package-proof success alone
never certifies a hosted release or application adoption.
