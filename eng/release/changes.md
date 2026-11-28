# Package delivery changes

The selected package-set manifest supplies the release version, full source revision and
archive inventory; the corresponding verification receipt records executed proofs. Together
with these change notes and the [compatibility contract](../../docs/compatibility.md), they
form the release handoff. Publication and hosted verification have their own receipts.

The package workflow now supports an explicit release version from clean committed inputs,
verification of existing archives without repacking, portable symbols and revision-pinned
README/Source Link metadata. Library CLR binding identity remains explicitly 1.0.0.0.
Unique local snapshots remain available. Release and symbol archives are hashed and retained;
repository-signed hosted packages are verified separately from upload ZIP identity.

No reviewed-agent graph builder, decision abstraction or additional MAF wrapper is added.
Consumers retain native graph composition and persisted executor/message identities.
Existing execution and persistence mechanisms retain their documented ownership contracts.

For consumers of `1.0.0-local.1793799717115.g3b793e78`, the retained relational ownership
repair corresponding to `f7a998ae352542b8cddb858e7a167178e0e4acd2` is already included in the
comparison baseline. The selected sixteen library projects have no runtime C# source delta
between that repair and `9ed4b03794accfab7a3be71a0f767d49d2b00aeb`. The subsequent delivery
work changes tooling, documentation and assembly/debug metadata, with no new public library
interface or supplied database migration. Two workflow projects explicitly reference native
`Microsoft.Agents.AI` in addition to Workflows.

Dependency changes relative to that consumed snapshot are MAF 1.26.0 → 1.28.0 and EF/
Microsoft.Extensions 10.0.13 → 10.0.15; Npgsql EF 10.0.3 and AI Evaluation 10.11.0 remain
the selected pins. These can affect native behavior despite unchanged Gloaming source.
MAF's `WorkflowTelemetryOptions.EnableSensitiveData` is obsolete in 1.28.0; consumers using
it with warnings as errors must review that native diagnostic. No universal checkpoint
conversion or CLR-version redirection is promised.

Consumers must update exact package versions, feed configuration, locks, adoption metadata
and documentation together. Retain migrations and original payload/checkpoint fixtures;
compare native models and execute application acceptance against the final hosted version.
The [test map](../../tests/README.md) identifies provider and process proof owners. A passing
package receipt records its actual scope; it does not replace application acceptance.
