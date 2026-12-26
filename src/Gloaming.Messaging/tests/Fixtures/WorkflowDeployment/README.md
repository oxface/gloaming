# Workflow deployment fixture

A small consumer that continues one stored workflow from separate commands, as separate deployments of an
application would. Each command is one finite operation with a fresh service provider. The [deployment
tests](../../MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) run the commands in their own
process and start one as a child process to kill it. [Workflow
deployments](../../../docs/workflow-deployments.md) says what an application must keep for its own.

The [fixtures](fixtures) hold the literal input and reply JSON of version 1.

## Run it by hand

You need the SDK of [global.json](../../../../../global.json) and a PostgreSQL database that you can throw
away. From the repository root:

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

`setup` creates the `exports` schema and its tables; no other command does.

## Run a bad release

Set `WORKFLOW_DEPLOYMENT_MODE` to `incompatible`, `missing-binding` or `wire-break`. `process` then exits
with 10 and records one inbox failure, and the stored workflow, outbox and envelope stay as they were. With
`incompatible`, `read` fails as well. Unset the variable and run `process` again after the inbox's retry
delay: the reply is processed.

`WORKFLOW_DEPLOYMENT_PAUSE_AFTER_SAVE=true` holds `process` after its database save and before the commit,
so that a test can kill it there. Only the executable reads the two variables.
