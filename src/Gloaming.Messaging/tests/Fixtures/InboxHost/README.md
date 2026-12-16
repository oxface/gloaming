# InboxHost: durable incoming render jobs over HTTP

Test-only executable fixture for the delivery suite. Start with the
[public delivery example](../../../samples/Delivery/README.md).

The host runs the delivery example's Rendering module as an inbox-only receiver. `POST /commands`
admits `exports.render` schema 1 or 2 from the `exports` producer (headers `X-Message-Id`,
`X-Message-Name`, `X-Message-Schema`), commits intake, then returns 202; duplicates also get 202
and conflicting reuse of an identity gets 409. A separate processing step creates one `RenderJob`
per export request, decoding v1 through the optional JSON codec. Its failure policy, codes and
limits are the sample's consumer policy
([RenderInboxFailurePolicy](../../../samples/Delivery/Rendering/RenderInboxFailurePolicy.cs)).
Optional bearer-token operator routes list, read and retry the fixed lane's dead letters; retry
needs the observed receipt ID and revision. The [OutboxHost](../OutboxHost/README.md) is the
matching HTTP sender.

## Run

```bash
export INBOX_DEMO_CONNECTION_STRING='Host=localhost;Database=inbox_demo;Username=demo;Password=***'
dotnet run --project src/Gloaming.Messaging/tests/Fixtures/InboxHost -- --setup
INBOX_DEMO_OPERATOR_TOKEN='<private token of at least 32 characters>' \
  dotnet run --project src/Gloaming.Messaging/tests/Fixtures/InboxHost -- --worker
```

`--setup` applies the migrations; nothing else migrates. Without `--worker` the host only takes
intake, and callers run `IInboxProcessor<RenderDbContext>` themselves. `INBOX_DEMO_URL` sets the
address (default `http://localhost:5087`). The tests are in
[Rendering](../../MessagingDelivery.IntegrationTests/Rendering) and
[Processes](../../MessagingDelivery.IntegrationTests/Processes).

## Processed-inbox cleanup

`--cleanup` runs one finite batch on a separate maintenance login, set through
`INBOX_DEMO_MAINTENANCE_CONNECTION_STRING`, `INBOX_DEMO_PROCESSED_BEFORE` (UTC, ending in `Z`) and
`INBOX_DEMO_CLEANUP_BATCH_SIZE` (1–1000). It refuses a login with more than the maintenance
grants.

Contracts: [inbox](../../../docs/inbox.md), [recovery](../../../docs/inbox-recovery.md),
[retention](../../../docs/inbox-retention.md) and
[schema compatibility](../../../docs/schema-compatibility.md).
