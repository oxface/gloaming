# Package delivery changes

Reviewed versions, changelogs and tagged source identify each release. Package-adoption logs
record executed proofs; Actions passes tested artifacts to isolated native publishers.
These change notes and the [compatibility contract](../../docs/compatibility.md) describe
upgrade obligations. Release workflows finish after registry upload; public availability
follows registry validation and propagation.

Release Please proposes reviewed versions and changelogs. Native dotnet/npm commands create and
publish archives; Actions passes tested candidates to isolated publishers and tags the source
after successful uploads. See [release operations](../../docs/releases.md) for the current flow.
The consumer proofs accept a package directory and version, with no local distribution or
release-manifest protocol. Library CLR binding identity remains explicitly 1.0.0.0.

No reviewed-agent graph builder, decision abstraction or additional MAF wrapper is added.
Consumers retain native graph composition and persisted executor/message identities.
Existing execution and persistence mechanisms retain their documented ownership contracts.

## First public 0.1.0 baseline

The first public train is 0.1.0. Consumers of unpublished 1.0.0 development snapshots explicitly
pin the new train and refresh locks; lower package version numbers do not imply lower CLR
AssemblyVersion. That binding identity stays 1.0.0.0. This is an active pre-1.0 interface line;
minor releases may introduce changes requiring consumer review.

Messages and contribution values now reject JSON deeper than 64 containers before durable
staging, even when a producer supplies more permissive serializer options. Such values were
not safely readable by retained/native readers. Contribution and workflow technical wrappers
now preserve the full 64-level payload allowance; the workflow JSON column and stored shape
are unchanged. Committed feeds and native JSON-text projection comparisons permit 65 levels,
including one source-row wrapper, while retaining independent byte and depth budgets. The
consumer-owned Kafka wire codec likewise permits one wrapper around a 64-level payload.
No data rewrite or supplied schema migration is introduced.

Evaluation gates now reject a missing native StringMetric value even if its interpretation
reports success. Empty and nonempty strings retain their selected interpretation behavior.
The Sales sample rejects undefined numeric reservation status at retained-state boundaries;
its existing valid enum numbers 1..7 stay unchanged. This is consuming-application policy.
No new public library mechanism or interface is introduced by these repairs.

For consumers of `1.0.0-local.1793799717115.g3b793e78`, dependency changes are MAF 1.26.0 → 1.28.0 and EF/
Microsoft.Extensions 10.0.13 → 10.0.15; Npgsql EF 10.0.3 and AI Evaluation 10.11.0 remain
the selected pins. These can affect native behavior independently of the library repairs above.
MAF's `WorkflowTelemetryOptions.EnableSensitiveData` is obsolete in 1.28.0; consumers using
it with warnings as errors must review that native diagnostic. No universal checkpoint
conversion or CLR-version redirection is promised.

Consumers must update exact package versions, feed configuration, locks, adoption metadata
and documentation together. Retain migrations and original payload/checkpoint fixtures;
compare native models and execute application acceptance against the final hosted version.
The [test map](../../tests/README.md) identifies provider and process proof owners. A passing
package adoption proof establishes its tested scope; it does not replace application acceptance.
