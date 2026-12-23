# Messaging test fixtures

Test-owned consumer code that a Messaging suite runs as a process. It is not a Gloaming package or a required application architecture; the supported
public example is [durable delivery](../../samples/Delivery/README.md).

| Fixture | Purpose | Owning tests |
| --- | --- | --- |
| [WorkflowDeployment](WorkflowDeployment/README.md) | Commands over stored workflow rows, bad candidates and a killed turn. | [Deployment tests](../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) |

The shared child-process harness is [ChildHost](../../../../tests/Support/Processes/ChildHost.cs).
