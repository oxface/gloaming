# Messaging executable test fixtures

Test-owned hosts that the Messaging suites drive. None is a Gloaming package or a required
application architecture; the supported public example is
[durable delivery](../../samples/Delivery/README.md).

| Fixture | Purpose | Owning tests |
| --- | --- | --- |
| [OutboxHost](OutboxHost/README.md) | HTTP sender and operator retry. | [Exports](../MessagingDelivery.IntegrationTests/Exports) |
| [InboxHost](InboxHost/README.md) | HTTP intake and operator retry. | [Rendering](../MessagingDelivery.IntegrationTests/Rendering), [inbox recovery process](../MessagingDelivery.IntegrationTests/Processes/InboxRecoveryProcessTests.cs) (registers its services in-process to retain deliveries) |
| [BrokerJourney](BrokerJourney/README.md) | Finite RabbitMQ round trip. | [Broker tests](../MessagingDelivery.IntegrationTests/Rendering/BrokerTests.cs) |
| [WorkflowDeployment](WorkflowDeployment/README.md) | Commands over stored workflow rows, bad candidates and a killed turn. | [Deployment tests](../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) |
| [Recurrence](Recurrence/README.md) | Recurrence consumer context. | [RecurrenceTests](../MessagingRecurrencePostgres.IntegrationTests/RecurrenceTests.cs) |
| [DueTimeIntent](DueTimeIntent/README.md) | Two due-time consumer modules. | [DueTimeIntentTests](../MessagingDueIntentsPostgres.IntegrationTests/DueTimeIntentTests.cs) |

The shared child-process harness is [ChildHost](../../../../tests/Support/Processes/ChildHost.cs).
