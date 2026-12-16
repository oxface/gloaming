# Workflow deployment continuity

A standalone consumer that runs every command as one finite operation with a fresh provider over
the same stored workflow rows. The checked-in [fixtures](fixtures) hold literal v1 input and reply
JSON. Nothing upgrades stored JSON or definition versions.

From the repository root, with the SDK selected by [global.json](../../../../../global.json) and a
disposable PostgreSQL database:

```bash
export WORKFLOW_DEPLOYMENT_CONNECTION='<disposable PostgreSQL connection string>'
dotnet build src/Gloaming.Messaging/tests/MessagingWorkflowDeployment.IntegrationTests/MessagingWorkflowDeployment.IntegrationTests.csproj -m:1
host=src/Gloaming.Messaging/tests/Fixtures/WorkflowDeployment/bin/Debug/net11.0/WorkflowDeployment.Proof.dll
dotnet $host setup
dotnet $host start 84179010-ce2a-4085-87f5-806c71b14a65 src/Gloaming.Messaging/tests/Fixtures/WorkflowDeployment/fixtures/input-v1.json
dotnet $host receive 84179010-ce2a-4085-87f5-806c71b14a65 src/Gloaming.Messaging/tests/Fixtures/WorkflowDeployment/fixtures/reply-v1.json e1140b42-2842-4775-b177-45ca37263e3d
dotnet $host process
dotnet $host read 84179010-ce2a-4085-87f5-806c71b14a65
dotnet $host signal 84179010-ce2a-4085-87f5-806c71b14a65
```

`setup` creates the disposable schema; no other command provisions storage.
`WORKFLOW_DEPLOYMENT_MODE=incompatible`, `missing-binding` or `wire-break` selects a deliberately
bad release: `process` exits 10 and records one inbox failure without changing the stored
workflow, outbox or envelope (only `incompatible` also fails `read`). Unset it and rerun `process`
to recover a valid retained reply after its inbox retry delay.
The [deployment tests](../../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) call
the same commands in-process. One launches `process` as a separate process and kills it after its
database save, using the test-only pause `WORKFLOW_DEPLOYMENT_PAUSE_AFTER_SAVE=true`. Only the
executable's entry point reads the mode and pause variables, so in-process commands ignore them.
Container setup for the tests is in
[development](../../../../../docs/development.md#native-provider-and-process-tests).

The [deployment guidance](../../../docs/workflow-deployments.md) covers compatible readers,
draining and migration obligations.
