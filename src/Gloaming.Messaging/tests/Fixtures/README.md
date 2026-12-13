# Messaging executable test fixtures

These hosts preserve consumer policy and fault/compatibility evidence. The supported
public example is [durable delivery](../../samples/Delivery/README.md). No fixture is a
Gloaming package or a required application architecture.

| Fixture | Retained purpose | Owning tests |
| --- | --- | --- |
| [OutboxHost](OutboxHost/README.md) | HTTP publisher, authorized fixed-route retry, backlog/readiness, metadata-only maintenance and abrupt death/accounting failure. | [Exports](../MessagingDelivery.IntegrationTests/Exports), [processes](../MessagingDelivery.IntegrationTests/Processes/OutboxRecoveryProcessTests.cs). |
| [InboxHost](InboxHost/README.md) | HTTP intake, authorized receipt-generation retry and separately credentialed cleanup. | [Rendering](../MessagingDelivery.IntegrationTests/Rendering), [processes](../MessagingDelivery.IntegrationTests/Processes/InboxRetentionProcessTests.cs). |
| [BrokerJourney](BrokerJourney/README.md) | Finite real-broker round trip and mixed-schema executable proof. Reuses the actual worker's transport adapters. | [Broker tests](../MessagingDelivery.IntegrationTests/Rendering/BrokerTests.cs), [schema processes](../MessagingDelivery.IntegrationTests/Processes/SchemaCompatibilityProcessTests.cs). |
| [WorkflowDeployment](WorkflowDeployment/README.md) | Finite consumer processes over stored workflow rows, incompatible candidates, process death and independently authored v1 JSON. | [Deployment tests](../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs). |
| [Recurrence](Recurrence/README.md) | Bounded calendar planning, actual TZDIR replacement and process recovery; independent maintenance/indication adapters. | [Provider/process tests](../MessagingOutboxPostgres.IntegrationTests/RecurrenceTests.cs). |
| [Contributions](Contributions/README.md) | Independent all-chunk imports and two-of-three offers with consumer budget acceptance, retained technical completion/timeout and process recovery. | [Contract tests](../MessagingOutboxPostgres.IntegrationTests/ContributionTests.cs), [consumer/process tests](../MessagingOutboxPostgres.IntegrationTests/ContributionConsumerTests.cs). |
| [Wakeups](Wakeups/README.md) | Dedicated native listener, independent retained hints, typed inbox/outbox workers, reconnect/fallback and terminal fault supervision; no new reusable mechanism. | [Native composition tests](../MessagingOutboxPostgres.IntegrationTests/WakeupTests.cs). |
| [DueTimeIntent](DueTimeIntent/README.md) | Public finite occurrence operations with distinct consumer policies, atomic outbox release, stale-generation rejection, process recovery and opaque payload release. | [Provider/composition](../MessagingOutboxPostgres.IntegrationTests/DueTimeIntentTests.cs), [races](../MessagingOutboxPostgres.IntegrationTests/DueTimeIntentTests.Races.cs), [processes](../MessagingOutboxPostgres.IntegrationTests/DueTimeIntentTests.Deployments.cs), [library contract](../MessagingOutboxPostgres.IntegrationTests/DueIntentContractTests.cs). |

Schemas, migration IDs and wire data are preserved. The Exports/Rendering CLR namespaces
and sample assemblies were renamed during consolidation; there are no external consumers.
The shared Linux child-process harness lives in [repository test support](../../../../tests/Support/Processes/ChildHost.cs).
Messaging's own [telemetry probe](../TestSupport/MessagingTelemetryProbe.cs) is a separate
non-packable project that the inbox and outbox suites reference.
