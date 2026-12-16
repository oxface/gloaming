# Messaging executable test fixtures

Test-owned hosts that the Messaging suites drive. None is a Gloaming package or a required
application architecture; the supported public example is
[durable delivery](../../samples/Delivery/README.md).

| Fixture | Purpose | Owning tests |
| --- | --- | --- |
| [OutboxHost](OutboxHost/README.md) | HTTP sender, operator retry, cleanup and process death. | [Exports](../MessagingDelivery.IntegrationTests/Exports), [processes](../MessagingDelivery.IntegrationTests/Processes) |
| [InboxHost](InboxHost/README.md) | HTTP intake, operator retry and cleanup. | [Rendering](../MessagingDelivery.IntegrationTests/Rendering), [processes](../MessagingDelivery.IntegrationTests/Processes) |
| [BrokerJourney](BrokerJourney/README.md) | Finite RabbitMQ round trip and mixed-schema journey. | [Broker tests](../MessagingDelivery.IntegrationTests/Rendering/BrokerTests.cs), [schema processes](../MessagingDelivery.IntegrationTests/Processes/SchemaCompatibilityProcessTests.cs) |
| [WorkflowDeployment](WorkflowDeployment/README.md) | Fresh processes over stored workflow rows and bad candidates. | [Deployment tests](../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) |
| [Recurrence](Recurrence/README.md) | Recurrence process recovery. | [RecurrenceTests](../MessagingRecurrencePostgres.IntegrationTests/RecurrenceTests.cs) |
| [Contributions](Contributions/README.md) | Import consumer and its process recovery. | [ContributionConsumerTests](../MessagingContributionsPostgres.IntegrationTests/ContributionConsumerTests.cs) |
| [DueTimeIntent](DueTimeIntent/README.md) | Two due-time consumer modules and Personnel's process recovery. | [DueTimeIntentTests](../MessagingDueIntentsPostgres.IntegrationTests/DueTimeIntentTests.cs), [processes](../MessagingDueIntentsPostgres.IntegrationTests/DueTimeIntentTests.Deployments.cs) |

The shared child-process harness is [ChildHost](../../../../tests/Support/Processes/ChildHost.cs).
