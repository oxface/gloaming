# Wholesale tests

Wholesale has two test projects below the browser. They share the helpers in
[`TestSupport`](../TestSupport/Wholesale.TestSupport.csproj), and this guide covers both.

| Project | Contents | Needs |
| --- | --- | --- |
| [`Wholesale.Tests`](../Tests/Wholesale.Tests.csproj) | Domain rules in memory, and the Api, the modules and local delivery in process. | One PostgreSQL container. |
| `Wholesale.IntegrationTests` | Classes that start a child process or use RabbitMQ: crash and restart, setup, operator commands and broker delivery. | One PostgreSQL and one RabbitMQ container. |

```bash
dotnet test --project samples/Wholesale/Tests/Wholesale.Tests.csproj
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj
```

Both need Docker Engine for Testcontainers; see [development setup](../../../docs/development.md).
The container fixtures and the process helper come from the
[test support projects](../../../tests/Support/).

## Start reading here

Each of these takes one module through its main path on the application's real registration:

- [Access](../Tests/Api/MembershipTests.cs): an administrator suspends a member and reactivates
  them, in the first test of the class.
- [Sales](../Tests/Journeys/SalesTests.cs): a draft order is created, changed and submitted
  against the customer's allowance.
- [Inventory](../Tests/Journeys/InventoryTests.cs): received stock is reserved for an order that
  Sales starts.

## What belongs here

Each Wholesale test proves that several Gloaming families work together in one application,
or it protects a sample policy such as membership administration, draft permissions or stock
reservation rules. A `// Composes:` comment, a `// Protects:` comment, or both, sit above each
test class:

```csharp
// Composes: ActorIdentity and Tenancy with RLS.
// Protects: draft-order queries.
public sealed partial class QueryTests(...)
```

A test that composes nothing and protects no sample policy restates a single family's
guarantee. It belongs in that family's suite; the [test map](../../../tests/README.md) lists
them.

| Folder | Project | Families composed |
| --- | --- | --- |
| `Journeys` | Tests | The main paths of Sales and Inventory, as listed above. |
| `Api` | Tests | ActorIdentity and Tenancy in the HTTP pipeline, with Auditing, CommandReceipts, EventReactions and tenant RLS for Sales. |
| `Api` | IntegrationTests | The Api's finite setup command, as a process. |
| `Domain` | Tests | EventSourcing inline state with Events serialization, for the replay of a stock position and the refusal of an invalid old receipt. The other classes compose nothing: Sales profile and reservation-state rules. All run in memory. |
| `DraftOrders`, `Queries` | Tests | ActorIdentity, Tenancy with RLS and the EntityFrameworkCore save coordinator around draft-order policy. |
| `Reactions` | Both | EventReactions with the EntityFrameworkCore save coordinator, CommandReceipts, Tenancy ownership validation and RLS. Tests holds the domain rules, IntegrationTests the saves and the crash cuts. |
| `EventPersistence` | Both | EventSourcing with Events serialization, Tenancy and the Messaging outbox. IntegrationTests holds stock regeneration. |
| `Reservations/Broker` | IntegrationTests | Messaging workflows, inbox, outbox and RabbitMQ with EventSourcing, on the worker's restricted logins. |
| `Reservations/Local` | Both | The same reservation flow without a broker. IntegrationTests adds CommandReceipts for operator signals, process recovery and the worker's login check. |
| Root | Both | Worker settings and startup checks in Tests. In IntegrationTests, Tenancy and Messaging workflow admission for the configured Organizations, and the Worker's Inventory operator commands. |

A class that uses `ChildHost` or RabbitMQ belongs in `Wholesale.IntegrationTests`, with all its
cases. Every other class belongs in `Wholesale.Tests`.

Each project shares its containers between all its classes. Every test creates its own databases,
logins and queues in them, so classes run in parallel. `ApiHost` runs the Api's `Program`
through `WebApplicationFactory`. A test of the Sales module without HTTP uses `SalesComposition`:
the Api's registration on its restricted logins, under row security. The table owner seeds,
injects faults and inspects. A class that inspects process-wide telemetry joins the
`Native telemetry` collection, which runs alone.

`TestEntryPoint` runs the command-receipt crash cuts as child processes through `--scenario`:
`receipt-before-commit` and `receipt-after-commit`. They hold the logins in
`ConnectionStrings__Access`, `ConnectionStrings__Sales` and `ConnectionStrings__Inventory` and have
a 60-second deadline. Other process tests launch the real Api and Worker. Startup refusal tests that
must show no connection was attempted point the host at a `ConnectionListener` that never answers;
a paired control row with valid input reaches it. Other refusal tests assert the exit status and
unchanged state.
