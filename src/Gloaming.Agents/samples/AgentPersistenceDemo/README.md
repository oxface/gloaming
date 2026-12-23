# Reconstructing document editor

An independent deterministic consumer of the four selected agent/conversation packages.
It uses a document-editor graph with native MAF agent binding and review request/response ports;
it imports no consuming application DTOs, authorization or module policy and makes no paid inference calls.

The sample's [context](DemoContext.cs) maps the three capabilities and its own selected document
head into schema `documents`. Both native save paths invoke the selected guards. The
[journey](AdoptionJourney.cs) starts a typed input, disposes graph/context/agent state, restores
and refines, then reconstructs and accepts without another model call. Visible proposals retain
their explicit schema version and survive working-context changes. A native transaction commits
all retained stores and the consumer-selected head/business result together. The stores save only
their own rows, so the journey saves the head itself.

```sh
# Supply only a disposable empty database through the environment.
dotnet run --project src/Gloaming.Agents/samples/AgentPersistenceDemo/AgentPersistenceDemo.csproj
```

`GLOAMING_AGENT_TEST_CONNECTION_STRING` is required. `EnsureCreated` is explicit disposable
proof setup; production modules own versioned migrations/provisioning and runtime grants.
The sample uses a fixed PostgreSQL transaction advisory lock namespace for its one document.
Real consumers choose complete lock keys, admission and contention behavior. The sample holds
one native transaction and connection across inference; a consumer can instead run the
checkpoint and history stores without a transaction, serialize turns with a lock or lease that
outlives one save, and update its head in a short transaction of its own (see the
[checkpoint store](../../Gloaming.Agents.Workflows.EntityFrameworkCore/README.md#ordering-writes-and-recovery)).
This sample is not a deployment model.

The [owning tests](../../tests/AgentsPersistence.Tests/AgentsPersistence.Tests.csproj) add isolation,
older-history branching, native tools/reduction, atomic rollback, grants/guards, concurrency,
pending-request type correlation and a failed turn that leaves no rows. Turn failure and
cancellation are proven [without a database](../../tests/Agents.Tests/Agents.Tests.csproj). Run:

```sh
dotnet test --project src/Gloaming.Agents/tests/AgentsPersistence.Tests/AgentsPersistence.Tests.csproj
```

Tests create/remove their own disposable PostgreSQL container through Testcontainers, at the
[provider-proof version](../../../../docs/compatibility.md#dependency-baseline).
