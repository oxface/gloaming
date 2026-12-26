# Workflow evaluations

A console program that runs one [evaluation set](../../Gloaming.Evaluations/README.md) against three implementations of the
same task, cleaning up the spaces in a document title:

| Target | What it is |
| --- | --- |
| `rules` | A Microsoft Agent Framework workflow without an agent |
| `agent` | A workflow with an agent, whose chat client is a stand-in that follows a script |
| `recorded` | Results that were recorded earlier |

It needs no database, no credentials and no model. Run it from the repository root:

```bash
dotnet run --project src/Gloaming.Evaluations/samples/WorkflowEvaluationDemo/WorkflowEvaluationDemo.csproj
# Only the workflow without an agent:
dotnet run --project src/Gloaming.Evaluations/samples/WorkflowEvaluationDemo/WorkflowEvaluationDemo.csproj -- rules
```

Without arguments, it makes six attempts, two cases for each target, with two calls of the scripted client. It exits with
an error code unless every attempt passes. Name the targets to run as arguments.

The reports go to `.artifacts/evaluations/<run>/`:

- `run.json` has every attempt and, when the `rules` target ran, the comparison of the others with it.
- `agent-report.html` and `agent-report.json` show the messages of the agent, in the formats of
  `Microsoft.Extensions.AI.Evaluation`. They are written only when the `agent` target ran.

[DocumentEvaluations](DocumentEvaluations.cs) has the cases, the check, the targets and the reports. Each attempt of `rules` and
`agent` builds a new workflow, and runs it with
[`StartWithoutCheckpointsAsync`](../../../Gloaming.Agents/Gloaming.Agents.Workflows/README.md). An attempt of `recorded` runs
none and returns its recorded result.

That all targets pass shows that the parts work together. It says nothing about the quality of a real model. For that, use a
real client, and cases, checks and thresholds of your own.
