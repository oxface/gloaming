# Gloaming

Gloaming provides independently selectable .NET libraries
for native APIs and workers. Consumers own application composition, domain rules, identity
admission, persistence setup, transport routing and deployment. Explicitly selected library
operations may own a bounded transaction and invoke consumer handlers under their documented
contracts.

Start with a selected family's setup and guarantees. A family folder groups packages,
documentation and tests; it does not introduce an umbrella dependency or application runtime.

| Family | Packages and purpose |
| --- | --- |
| [Evaluations](src/Gloaming.Evaluations/README.md) | Typed evaluation sets across ordinary code, agents and workflows, with native metrics and bounded execution. |
| [Agents](src/Gloaming.Agents/README.md) | Optional native MAF history/checkpoint persistence and typed in-process lifecycle helpers. |
| [Conversations](src/Gloaming.Conversations/README.md) | MAF-free ordered visible envelopes with explicit consumer payload types and versions. |
| [ActorIdentity](src/Gloaming.ActorIdentity/README.md) | Executing actor/initiator context and optional native ASP.NET Core integration. |
| [Tenancy](src/Gloaming.Tenancy/README.md) | Selected-tenant/tenantless context and optional HTTP admission. |
| [Persistence](src/Gloaming.Persistence/README.md) | EF ownership filtering/protected writes and optional PostgreSQL RLS. |
| [EntityFrameworkCore](src/Gloaming.EntityFrameworkCore/README.md) | The save coordinator: explicit preparation and validation through native EF saving. |
| [CommandReceipts](src/Gloaming.CommandReceipts/README.md) | Logical action/result retention and cooperating-writer serialization on the caller's PostgreSQL, SQL Server or SQLite transaction. |
| [Events](src/Gloaming.Events/README.md) | Independent JSON serialization/upcasting and event-history utilities. |
| [EventReactions](src/Gloaming.EventReactions/README.md) | Local event buffers, ordered reactions and optional EF preparation. |
| [EventSourcing](src/Gloaming.EventSourcing/README.md) | Aggregate bookkeeping, optional native EF write/rebuild operations and a committed feed with secondary projection generations on PostgreSQL or SQLite. |
| [Json](src/Gloaming.Json/README.md) | Depth, PostgreSQL JSONB storability and number-expansion admission and a store-owned UTF-8 size budget for durable JSON values, and length and PostgreSQL text admission for identity text, shared by Messaging, event storage and Auditing; conversation transcripts use its size budget. |
| [Auditing](src/Gloaming.Auditing/README.md) | Explicit accepted-change envelopes and transactional EF staging. |
| [StorageVerification](src/Gloaming.StorageVerification/README.md) | One call that compares the Gloaming storage an application registered with what the running version needs: Messaging and receipt tables and tenant row security. The storage packages bring it. |
| [Messaging](src/Gloaming.Messaging/README.md) | Incoming/outgoing envelopes, callable inbox/outbox roles, optional polling hosts, PostgreSQL, SQL Server and SQLite delivery and bounded continuations. |

## Use Gloaming

Select the independently needed packages from NuGet.org and pin one Gloaming version for all
of them. [Package compatibility](docs/compatibility.md) covers versioning, and the
[changelog](CHANGELOG.md) lists each release's changes. To install from the current release:

<!-- x-release-please-start-version -->

```sh
dotnet add package Gloaming.ActorIdentity --version 0.3.0
```

<!-- x-release-please-end -->

The [development guide](docs/development.md) covers native builds and tests. The
[package smoke consumer](tests/PackageSmoke/README.md) restores and compiles against unpublished
SDK-packed candidates before release; [release operations](docs/releases.md) covers publication.

[Modular monolith patterns](modular-monolith-patterns/README.md) describe how to initialize
or adapt an application and add named modules, state-stored or event-sourced aggregates,
identity setup and durable handoff. Give an agent that folder and the requested module map;
the documents supply the workflow and completion checks.

## Examples and proofs

- [Workflow evaluations](src/Gloaming.Evaluations/samples/WorkflowEvaluationDemo/README.md): one typed set against deterministic and agent workflows, plus recorded output scoring.
- [Native agent persistence](src/Gloaming.Agents/samples/AgentPersistenceDemo/README.md): deterministic document-editor reconstruction, refinement and acceptance in one consumer-owned transaction.
- [Native actor/tenant composition](src/Gloaming.Tenancy/docs/composition.md): explicit DI scopes and independent context establishment, without a business sample.
- [Ownership](src/Gloaming.Persistence/samples/PersistenceDemo/README.md): module-owned contexts/migrations, protected writes and ordinary native transactions.
- [Counter storage](src/Gloaming.EventSourcing/tests/Fixtures/CounterStorage/README.md): a test-owned EventSourcing mapping that the provider tests run.
- [Durable delivery](src/Gloaming.Messaging/samples/Delivery/README.md): independent module libraries, producer API and separately selected worker roles.
- [Wholesale](samples/Wholesale/README.md): Access, Sales and Inventory compose the cross-family reference application, with consumer-owned business policy and real runtime/browser proofs.

Fault injection and process hosts belong to tests, including
[Messaging fixtures](src/Gloaming.Messaging/tests/Fixtures/README.md).

## Develop

Use the .NET SDK pinned by `global.json`, Node 24 for repository/release tools, and a
Docker Engine for provider/process tests.

**[Find and run tests](tests/README.md):** library suites live under each
`src/Gloaming.*/tests` directory. Root `tests` covers cross-family composition and architecture;
Wholesale owns its application integration/runtime suites. The solution includes all of them.

```bash
dotnet tool restore
dotnet build Gloaming.slnx
dotnet test --project src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCore.Tests/EntityFrameworkCore.Tests.csproj --no-build --no-restore
dotnet test --project tests/ContextComposition.Tests/ContextComposition.Tests.csproj
dotnet test --project tests/Architecture.Tests/Architecture.Tests.csproj
```

Family-local READMEs list their own suites. See the [development commands](docs/development.md),
[repository workflow](docs/conventions/repository.md) and [.NET conventions](docs/conventions/dotnet.md).
Test project names select their suite; [CI](docs/development.md#ci) runs the suites a pull
request affects and the package smoke, and every test suite in full on `main` and the release
PR.

Start reports and proposals in an issue; see [Contributing](CONTRIBUTING.md).

See the [public documentation](docs/README.md), [glossary](CONTEXT.md) and
[test guide](tests/README.md). Current capabilities, setup and supported limits remain beside
their owning libraries.
