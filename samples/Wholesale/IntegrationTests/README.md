# Wholesale integration proofs

One product test executable owns API, module and worker integration:

```bash
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj
```

Use the repository .NET SDK, reachable PostgreSQL/RabbitMQ through Testcontainers, and the
[local infrastructure instructions](../../../docs/development.md). The project links each
neutral PostgreSQL/RabbitMQ/process helper once. Native telemetry cases run in a nonparallel
collection because their exporters observe process-wide sources; other capability classes
retain ordinary xUnit parallelism.

| Folder                   | Retained obligation                                                                                                                                                                                                                                              |
| ------------------------ | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Api`                    | Native authentication/admission/antiforgery, membership concurrency, profiles/audit, private draft permissions, restricted HTTP credentials/RLS, historical Access migration and telemetry. New product draft lifecycle/allowance rollback assertions live here. |
| `Domain` / `DraftOrders` | Immutable Sales profile/draft decisions, relational children, root concurrency, complete candidate acceptance and rollback; event-sourced decisions live with Inventory.                                                                                         |
| `Reactions`              | Required local allowance reactions, save/commit distinctions, cancellation, faults and rejected proposals; native Sales command-receipt concurrency and real crash/lost-response recovery.                                                                       |
| `Queries`                | SQL filtering/joins, complete permitted counts/pages, caller-owned transaction snapshots and independent restricted-role RLS lifecycle/receipt replay proofs.                                                                                                    |
| `EventPersistence`       | Literal histories, codecs/upcasting, exact native reads, append/rebuild/regeneration, inbox/outbox faults, real broker assertions, cancellation/process death/ambiguous commit.                                                                                  |
| `Reservations/Broker`    | Original stock-issue and compensation behavior, RabbitMQ/process recovery, Sales reply RLS/dead letters and restricted outbox dispatch/retention/migration assertions.                                                                                           |
| `Reservations/Local`     | Broker-free public intake, separate transactions, observation and the three real process-death handoff cuts; native Sales signal receipts and repeated operator decisions. Worker child processes explicitly select `Transport=local`.                           |
| `Scenarios`              | Finite fixture/journey helpers retained for active module proofs. They call live module Contracts; no copied product implementation.                                                                                                                             |

`TestEntryPoint` dispatches the test-owned child scenarios `history`, `schema-evolution`,
`receipt-before-commit` and `receipt-after-commit` through `--scenario`. Ordinary execution
uses the installed xUnit/MTP runner. The parent tests supply the child's disposable database
via `WHOLESALE_SCENARIO_CONNECTION`; each child has a 60-second deadline.
Normal tests never route to these branches accidentally. Canonical product commands have separate
real-process coverage in `ProductOperationsTests`, and regeneration launches the real Worker.

The Access SQL fixture and [Inventory event literals](Fixtures/Inventory/README.md) are
Wholesale-owned compatibility inputs. Module migrations remain in their owning modules.
See the [test map](../../../tests/README.md) for current proof ownership.

Local/broker route-exclusion proofs live in `Reservations/Local` and
`Reservations/Broker`, using a synthetic unselected route. `Api/ProfileMigrationTests` proves
the Sales retirement upgrade preserves profiles, audit and queued envelopes, removes listing
storage and stops profile publication; native HTTP RLS proofs reject and revoke old outbox grants.

`OrganizationAdmissionTests` proves that workflow messages, Sales workflow starts and Worker
operator roles admit only the configured Organizations. Fixtures admit `wholesale-alpha` and
`wholesale-beta` explicitly.
