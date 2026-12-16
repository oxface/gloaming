# BrokerJourney: separate modules over RabbitMQ

Test-only executable fixture for the delivery suite. Start with the
[public delivery example](../../../samples/Delivery/README.md), whose worker uses the same
transport adapters.

A finite console run composes the delivery example's Exports and Rendering modules, which the
[OutboxHost](../OutboxHost/README.md) and [InboxHost](../InboxHost/README.md) also host over HTTP.
Each keeps its own context, schema and
migrations, in one database or two. The journey migrates both, submits an export, publishes its
command to a private durable queue with confirmations, commits intake before the manual ack,
processes it into one `RenderJob` and deletes the queue.
[Gloaming.Messaging.RabbitMQ](../../../Gloaming.Messaging.RabbitMQ/README.md) owns the session.

```bash
export MESSAGING_DEMO_SENDER_CONNECTION_STRING='Host=localhost;Database=exports_demo;Username=demo;Password=***'
export MESSAGING_DEMO_RECEIVER_CONNECTION_STRING='Host=localhost;Database=rendering_demo;Username=demo;Password=***'
export MESSAGING_DEMO_RABBITMQ='amqp://demo:***@localhost:5672'
dotnet run --project src/Gloaming.Messaging/tests/Fixtures/BrokerJourney/Messaging.BrokerJourney.csproj
```

Use disposable databases: the journey dispatches and processes at most one eligible row. The
[broker tests](../../MessagingDelivery.IntegrationTests/Rendering/BrokerTests.cs) run it against a
real broker.

## Schema compatibility journey

```bash
dotnet run --project src/Gloaming.Messaging/tests/Fixtures/BrokerJourney/Messaging.BrokerJourney.csproj -- --schema-compatibility
```

On fresh databases, this mode submits and takes in a v1 command, then submits v2, processes both
and checks that each database still holds the original schemas and payloads. It prints
`retained schemas=1,2; local jobs=2; original envelopes unchanged`. The
[schema-compatibility contract](../../../docs/schema-compatibility.md) gives the rollout and
rollback rules; the
[schema process tests](../../MessagingDelivery.IntegrationTests/Processes/SchemaCompatibilityProcessTests.cs)
run this mode and also kill and restart the delivery worker's roles while both versions are
retained.

Contracts: [inbox](../../../docs/inbox.md) and [observability](../../../docs/observability.md).
