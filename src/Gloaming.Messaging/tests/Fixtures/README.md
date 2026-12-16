# Messaging executable test fixtures

These hosts preserve consumer policy and fault/compatibility evidence. The supported
public example is [durable delivery](../../samples/Delivery/README.md). No fixture is a
Gloaming package or a required application architecture.

| Fixture | Retained purpose | Owning tests |
| --- | --- | --- |
| [OutboxHost](OutboxHost/README.md) | HTTP publisher, authorized fixed-route retry, backlog/readiness and accounting failure. | [Exports](../MessagingDelivery.IntegrationTests/Exports). |
| [InboxHost](InboxHost/README.md) | HTTP intake and authorized receipt-generation retry. | [Rendering](../MessagingDelivery.IntegrationTests/Rendering). |
| [BrokerJourney](BrokerJourney/README.md) | Finite real-broker round trip. Reuses the actual worker's transport adapters. | [Broker tests](../MessagingDelivery.IntegrationTests/Rendering/BrokerTests.cs). |
| [WorkflowDeployment](WorkflowDeployment/README.md) | Finite consumer commands over stored workflow rows, incompatible candidates, process death and independently authored v1 JSON. | [Deployment tests](../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs). |
| [Recurrence](Recurrence/README.md) | Bounded calendar planning and recovery; independent maintenance/indication adapters. | [Provider tests](../MessagingOutboxPostgres.IntegrationTests/RecurrenceTests.cs). |
| [Contributions](Contributions/README.md) | Independent all-chunk imports and two-of-three offers with consumer budget acceptance, retained technical completion/timeout and recovery. | [Contract tests](../MessagingOutboxPostgres.IntegrationTests/ContributionTests.cs), [consumer tests](../MessagingOutboxPostgres.IntegrationTests/ContributionConsumerTests.cs). |
| [DueTimeIntent](DueTimeIntent/README.md) | Public finite occurrence operations with distinct consumer policies, atomic outbox release, stale-generation rejection, recovery and opaque payload release. | [Provider/composition](../MessagingOutboxPostgres.IntegrationTests/DueTimeIntentTests.cs), [races](../MessagingOutboxPostgres.IntegrationTests/DueTimeIntentTests.Races.cs), [library contract](../MessagingOutboxPostgres.IntegrationTests/DueIntentContractTests.cs). |

The shared Linux child-process harness lives in [repository test support](../../../../tests/Support/Processes/ChildHost.cs).
Messaging's own [telemetry probe](../TestSupport/MessagingTelemetryProbe.cs) is a separate
non-packable project that the inbox and outbox suites reference.
