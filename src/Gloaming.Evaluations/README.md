# Evaluations family

Runs one set of cases and checks against several implementations and reports what each of them did.

| Package | Use it for |
| --- | --- |
| [Gloaming.Evaluations](Gloaming.Evaluations/README.md) | Typed cases, checks and targets, a runner with limits, and a report. It references `Microsoft.Extensions.AI.Evaluation` and no agent, workflow, EF Core or vendor package. |

[Workflow evaluations](samples/WorkflowEvaluationDemo/README.md) runs one set against a workflow without an agent, an
agent and recorded results. The [test guide](../../tests/README.md#maintained-suites) lists the suite.
