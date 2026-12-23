# Messaging test fixtures

Test-owned consumer code that the Messaging suites use; only WorkflowDeployment runs as a
process. None is a Gloaming package or a required application architecture; the supported
public example is [durable delivery](../../samples/Delivery/README.md).

| Fixture | Purpose | Owning tests |
| --- | --- | --- |
| [WorkflowDeployment](WorkflowDeployment/README.md) | Commands over stored workflow rows, bad candidates and a killed turn. | [Deployment tests](../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) |
| [Recurrence](Recurrence/README.md) | Recurrence consumer context. | [Recurrence suite](../MessagingRecurrencePostgres.IntegrationTests/RecurrenceProof.cs) |

The shared child-process harness is [ChildHost](../../../../tests/Support/Processes/ChildHost.cs).
