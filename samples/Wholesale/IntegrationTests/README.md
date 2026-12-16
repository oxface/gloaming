# Wholesale integration tests

```bash
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj
```

The suite needs a container engine for PostgreSQL and RabbitMQ through Testcontainers; see
[development setup](../../../docs/development.md). Shared PostgreSQL, RabbitMQ and process
helpers come from the [test support projects](../../../tests/Support/).

## What belongs here

Each Wholesale test proves that several Gloaming families work together in one application,
or it protects a sample policy such as membership administration, draft permissions or stock
reservation rules. A `// Composes:` comment, a `// Protects:` comment, or both, sit above each
test class:

```csharp
// Composes: the Messaging inbox and outbox, EventSourcing, Auditing, Tenancy and
// ActorIdentity in one transaction.
public sealed class InboxDispatchTests(...)
```

A test that composes nothing and protects no sample policy restates a single family's
guarantee. It belongs in that family's suite; the [test map](../../../tests/README.md) lists
them.

| Folder | Families composed |
| --- | --- |
| `Api` | ActorIdentity and Tenancy in the HTTP pipeline, with Auditing, CommandReceipts, EventReactions and Persistence RLS for Sales. |
| `Domain`, `DraftOrders`, `Queries` | ActorIdentity, Tenancy and the EntityFrameworkCore save coordinator around Sales profile and draft-order policy. |
| `Reactions` | EventReactions with the EntityFrameworkCore save coordinator, CommandReceipts and Tenancy ownership validation. |
| `EventPersistence` | EventSourcing with Events serialization, Tenancy, Auditing, the Messaging inbox and outbox, and RabbitMQ. |
| `Reservations/Broker` | Messaging workflows, inbox, outbox and RabbitMQ with EventSourcing, and the Sales tables under Persistence RLS with restricted logins. |
| `Reservations/Local` | The same reservation flow without a broker, with CommandReceipts for operator signals. |
| Root | Tenancy and Messaging workflow admission for the configured Organizations; EventSourcing and Messaging in the product setup and Worker commands. |

Classes that inspect process-wide telemetry join the `Native telemetry` collection, which runs
alone. `Scenarios` holds test-owned journeys that call the module Contracts. `TestEntryPoint`
runs the command-receipt crash cuts as child processes through `--scenario`:
`receipt-before-commit` and `receipt-after-commit`. They use the database in
`WHOLESALE_SCENARIO_CONNECTION` and have a 60-second deadline. Other process tests launch the
real Api and Worker. Startup refusal tests that must show no connection was attempted point the
host at a `ConnectionListener` that never answers; a paired control row with valid input reaches
it. Other refusal tests assert the exit status and unchanged state. The
[Inventory event literals](Fixtures/Inventory/README.md) are
Wholesale-owned payload fixtures.
