# Wholesale integration tests

```bash
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj
```

The suite needs Docker Engine for PostgreSQL and RabbitMQ through Testcontainers; see
[development setup](../../../docs/development.md). Shared PostgreSQL, RabbitMQ and process
helpers come from the [test support projects](../../../tests/Support/).

## What belongs here

Each Wholesale test proves that several Gloaming families work together in one application,
or it protects a sample policy such as membership administration, draft permissions or stock
reservation rules. A `// Composes:` comment, a `// Protects:` comment, or both, sit above each
test class:

```csharp
// Composes: ActorIdentity and Tenancy.
// Protects: draft-order queries.
public sealed partial class QueryTests(...)
```

A test that composes nothing and protects no sample policy restates a single family's
guarantee. It belongs in that family's suite; the [test map](../../../tests/README.md) lists
them.

| Folder | Families composed |
| --- | --- |
| `Api` | ActorIdentity and Tenancy in the HTTP pipeline, with Auditing, CommandReceipts, EventReactions and Persistence RLS for Sales. |
| `Domain` | None: Sales profile and reservation-state rules, in memory. |
| `DraftOrders`, `Queries` | ActorIdentity, Tenancy, Persistence RLS and the EntityFrameworkCore save coordinator around draft-order policy. |
| `Reactions` | EventReactions with the EntityFrameworkCore save coordinator, CommandReceipts and Tenancy ownership validation. |
| `EventPersistence` | EventSourcing with Events serialization, Tenancy and the Messaging outbox. |
| `Reservations/Broker` | Messaging workflows, inbox, outbox and RabbitMQ with EventSourcing, on the worker's restricted logins. |
| `Reservations/Local` | The same reservation flow without a broker, with CommandReceipts for operator signals, and the worker's login check. |
| Root | Tenancy and Messaging workflow admission for the configured Organizations; EventSourcing and Messaging in the product setup and Worker commands. |

The project starts one PostgreSQL and one RabbitMQ container. Every test creates its own databases,
logins and queues in them, so classes run in parallel. `Api/ApiHost` runs the host that the Api's
`Program` runs, on a test server. A test of the Sales module without HTTP uses `SalesComposition`:
the Api's registration on its two restricted logins, under row security. The table owner seeds,
injects faults and inspects. A class that inspects process-wide telemetry joins the
`Native telemetry` collection, which runs alone.
`TestEntryPoint` runs the command-receipt crash cuts as child processes through `--scenario`:
`receipt-before-commit` and `receipt-after-commit`. They hold the logins in
`ConnectionStrings__Access` and `ConnectionStrings__Sales` and have a 60-second deadline. Other
process tests launch the real Api and Worker. Startup refusal tests that must show no connection was
attempted point the host at a `ConnectionListener` that never answers; a paired control row with
valid input reaches it. Other refusal tests assert the exit status and unchanged state. The
[Inventory event literals](../Tests/Fixtures/Inventory/README.md) are Wholesale-owned payload fixtures.
