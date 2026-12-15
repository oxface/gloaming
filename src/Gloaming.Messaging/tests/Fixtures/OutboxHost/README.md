# OutboxHost: transactional outgoing commands over HTTP

Test-only executable fixture for the delivery suite. Start with the
[public delivery example](../../../samples/Delivery/README.md).

The host runs the delivery example's Exports module, which submits a draft export once and stages
its `exports.render` command (schema 1, or schema 2 when selected) in the same native transaction.
A fixture-owned HTTP publisher sends it to a configured receiver. `ExportOutboxFailurePolicy`
retries transport failures until the third failure in a cycle and dead-letters unsupported
contracts; its codes and limits are fixture policy. Optional bearer-token operator routes list,
read and retry the fixed route's dead letters. The [InboxHost](../InboxHost/README.md) is the
matching HTTP receiver; the [BrokerJourney](../BrokerJourney/README.md) composes the same
modules over RabbitMQ.

## Run

Use a disposable PostgreSQL database and an HTTP endpoint that accepts the command JSON:

```bash
export OUTBOX_DEMO_CONNECTION_STRING='Host=localhost;Database=outbox_demo;Username=demo;Password=***'
export OUTBOX_DEMO_RECEIVER='http://localhost:8080/commands'
dotnet run --project src/Gloaming.Messaging/tests/Fixtures/OutboxHost -- --setup
dotnet run --project src/Gloaming.Messaging/tests/Fixtures/OutboxHost
OUTBOX_DEMO_OPERATOR_TOKEN='<private token of at least 32 characters>' \
  dotnet run --project src/Gloaming.Messaging/tests/Fixtures/OutboxHost -- --serve --worker
```

With no arguments the host runs one finite journey: migrate, submit a draft and dispatch at most
one eligible row. `--setup` only migrates; `--serve`, `--worker` and `--cleanup` never migrate.
`--serve` hosts the operator
routes (only when `OUTBOX_DEMO_OPERATOR_TOKEN` is set) and `/health/live`; `--worker` adds the
dispatch worker under native StopHost supervision. `OUTBOX_DEMO_LEASE_SECONDS` sets the lease
duration (default 30). The tests are in
[Exports](../../MessagingDelivery.IntegrationTests/Exports) and
[Processes](../../MessagingDelivery.IntegrationTests/Processes).

## Completed-outbox cleanup

`--cleanup` runs one finite batch on a separate maintenance login, set through
`OUTBOX_DEMO_MAINTENANCE_CONNECTION_STRING`, `OUTBOX_DEMO_COMPLETED_BEFORE` (UTC, ending in `Z`)
and `OUTBOX_DEMO_CLEANUP_BATCH_SIZE` (1–1000). It refuses a login with more than the
maintenance grants.

Contracts: [recovery](../../../docs/outbox-recovery.md), [retention](../../../docs/outbox-retention.md),
[schema compatibility](../../../docs/schema-compatibility.md) and
[observability](../../../docs/observability.md).
