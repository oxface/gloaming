# Verify the resulting application

Apply the target repository's checks, then verify the selected behavior. Record actual commands
and outcomes; a project list or copied test does not establish working composition.

## Build and architecture

- Restore/build the selected solution with its pinned SDK/packages.
- Prove locked restore with the exact selected Gloaming archives from an initially empty package
  cache. Record the archive source and any temporary bridge; a warm cache can hide distribution gaps.
- Run the [module map test](structure.md#module-map), and see it fail once for a planted reference
  that the map does not list. Verify modules do not reference host projects.
- Verify business callers use Contracts, with an
  [ArchUnitNET test](libraries.md#test-boundaries-between-types-with-archunitnet); composition and
  migration roots may reference native implementation configuration deliberately.
- Ensure library dependencies match selected capabilities and local package versions restore
  without Gloaming source ProjectReferences.
- Verify all solution, tooling and CI paths against the actual target repository.
- Include selected SDK-style AppHosts/shared orchestration projects in solution checks. Verify
  the pinned CLI can start the exact host as well; solution build alone does not prove CLI startup.

Run the scaffold's own formatting/analyzer checks with its generated-file policy.

## Module persistence

For each requested module, exercise a real accepted operation and read it through its API.
Cover invalid/stale work, native rollback and module/tenant isolation. A new module's schema,
migrations and migration history belong to it.
Exercise denied direct Contracts calls as well as HTTP authorization. For first-login account
creation, race registration of one issuer/subject and verify one account and its selected audit.
Keep global pre-admission registry checks distinct from tenant-owned persistence isolation.

Use the actual provider for provider guarantees. If data already exists, prove a populated
forward migration and compatible payload/result readers; a new empty database is insufficient.
For selected event sourcing, include event/head/inline-state atomicity and optimistic conflicts.
For transactional audit, inject a database failure and check from fresh state that neither
business nor history writes remain. Use each module's runtime role to attempt a read of another
module's table, a schema change and audit updates/deletes, alongside successful permitted
operations.

For RLS, verify restricted runtime credentials, policies, transaction-local context, denied
foreign writes and unfiltered SQL behavior. Query filters alone cannot prove these properties.

## Hosts and operations

Verify Server startup and one real endpoint. Verify Migrator applies the selected migrations
and exits with failure when setup fails. Verify AppHost resource references, migration completion
ordering and configured readiness before claiming local orchestration works.

Test the Server through its real entry point:
[`WebApplicationFactory<Program>`](https://learn.microsoft.com/en-us/aspnet/core/test/integration-tests)
runs the application's own `Program`, so the tests use its registrations, middleware order and
endpoints. Give it test settings instead of composing a second host for the tests.
[`ApiFactory`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/TestSupport/ApiFactory.cs)
is a compiled example. It passes test connection strings and a fictional identity provider as host
settings, and keeps the protection keys in memory unless a test names a directory for them. Its
requests stay in memory, so it does not prove a real port, TLS or a login at the provider.

For configured OIDC, use the actual local issuer for one login/callback/protected/logout flow.
Test-only authentication verifies application policy separately and does not certify OIDC.
Restart the developer stack and verify persistent data, identity mappings and signed-in cookies.
An E2E stack owns separate data, identity/key storage, ports and lifecycle; prove it leaves the
developer stack intact and retains ownership information when cleanup fails.
A selected worker must establish fresh admitted scopes, propagate cancellation, expose faults
and follow the chosen native supervision/restart policy.

For the selected .NET/React/Vite profile, complete its
[clean-consumer acceptance sequence](dotnet-react-vite.md#clean-consumer-acceptance).

## Durable behavior

When messaging is selected, prove transactional enqueue/intake, duplicate handling, rollback,
competing consumers, uncertain completion and actual process recovery. External provider effects
need their own idempotency/reconciliation policy.

When command receipts are selected, prove replay of the original result after uncertain commit,
input conflict and current authorization. Do not repeat a business decision because decoding an
old retained result fails.

## Test suites and CI

Let the name of a test project select its suite. Choose `.Tests`, `.IntegrationTests` or
`.SystemTests` by what the suite starts, not by how long it takes. A new test project then needs no
change in CI. A project with another name, or one that is missing from the solution, runs in no
suite and CI stays green, so verify that a test rejects both, as
[`ProjectNameTests`](https://github.com/oxface/gloaming/blob/main/tests/Architecture.Tests/ProjectNameTests.cs)
does. What each suffix stands for, and the command that runs it, is in the
[adoption guide](https://github.com/oxface/workflows/blob/v2.0.0/docs/adoption.md#test-suites-and-shards)
of the [shared CI workflow](libraries.md#when-to-share-a-ci-workflow).

Run every suite on every pull request until a measured full run is too slow. Selecting tests by
change then earns its place by the [same measure as Nx](libraries.md#when-to-add-nx). Set a time
budget for the full run from measured runs, and let a change that exceeds it say what it will cut.
Do not retry a failed test automatically, because a retry hides the test that needs repair.

Gloaming's [test strategy](https://github.com/oxface/gloaming/blob/main/tests/STRATEGY.md) is an
example. Gloaming's container fixtures, such as
[`PostgreSqlFixture`](https://github.com/oxface/gloaming/blob/main/tests/Support/PostgreSql/PostgreSqlFixture.cs),
are in no package: copy what you need.

## Handoff

Update the consuming application's architecture and setup docs: link to the module map, and
record native infrastructure, credentials/configuration names and transaction owners.
Report implemented behavior, checks actually run, configuration still required and unresolved
business decisions. Keep unsupported guarantees explicit. Avoid empty placeholders and invented
extra modules merely to fill the preferred layout.
Distinguish fresh execution from historical evidence, retained automated checks from one-off
fixtures, and local results from remote CI/deployment. Name the reviewed source revision,
package versions/archive source and selected capability coverage; a first access slice does not
certify every library family.
