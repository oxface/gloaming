# Workflow deployment continuity

A standalone consumer that runs every command in a fresh finite process over the same stored
workflow rows. The checked-in [fixtures](fixtures) hold literal v1 input and reply JSON, including
a reply missing a required field. Nothing upgrades stored JSON or definition versions.

From the repository root, with the SDK selected by [global.json](../../../../../global.json) and a
disposable PostgreSQL database:

```bash
export WORKFLOW_DEPLOYMENT_CONNECTION='<disposable PostgreSQL connection string>'
dotnet build src/Gloaming.Messaging/tests/MessagingWorkflowDeployment.IntegrationTests/MessagingWorkflowDeployment.IntegrationTests.csproj -m:1
host=src/Gloaming.Messaging/tests/Fixtures/WorkflowDeployment/bin/Debug/net10.0/WorkflowDeployment.Proof.dll
dotnet $host setup
dotnet $host start 84179010-ce2a-4085-87f5-806c71b14a65 src/Gloaming.Messaging/tests/Fixtures/WorkflowDeployment/fixtures/input-v1.json
dotnet $host receive 84179010-ce2a-4085-87f5-806c71b14a65 src/Gloaming.Messaging/tests/Fixtures/WorkflowDeployment/fixtures/reply-v1.json e1140b42-2842-4775-b177-45ca37263e3d
dotnet $host process
dotnet $host read 84179010-ce2a-4085-87f5-806c71b14a65
dotnet $host signal 84179010-ce2a-4085-87f5-806c71b14a65
```

`setup` creates the disposable schema; no other command provisions storage. `drain` exits 12
while local work remains. `WORKFLOW_DEPLOYMENT_MODE=incompatible`, `missing-binding` or
`wire-break` selects a deliberately bad release: `process` exits 10 and records one inbox failure
without changing the stored workflow, outbox or envelope (only `incompatible` also fails `read`).
Unset it and rerun `process` to recover a valid retained reply after its inbox retry delay;
compatible code does not repair malformed required input.
`WORKFLOW_DEPLOYMENT_PAUSE_AFTER_SAVE=true` is the test-only pause the
[deployment tests](../../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) use to
kill the process after its database save. Container setup for the tests is in
[development](../../../../../docs/development.md#native-provider-and-process-tests).

The [deployment guidance](../../../docs/workflow-deployments.md) covers compatible readers,
draining and migration obligations.
