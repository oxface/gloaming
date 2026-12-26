# 0032: Typed evaluations with .NET metrics

Date: 2026-10-29. Status: Implemented.

## Context

One set of cases should compare ordinary code, workflows and agents, and score recorded output without
producing it again. A runner that required an agent or a model provider would tie those choices together.

## Decision

`Gloaming.Evaluations` is one optional package with typed cases, targets and checks over the metrics of
`Microsoft.Extensions.AI.Evaluation`. It references no agent, workflow or vendor package.

- **The runner validates the whole selection first**, and then runs a finite number of attempts with fresh
  input and bounded concurrency.
- **A metric that is missing, unknown or in error never passes.**
- **One limit counts the model calls of a run**, each request that a wrapped client sends, because one call of
  an agent can hide a loop of requests.
- **Cancellation is cooperative.** The runner waits for the cleanup of a target and doesn't abandon running
  work to meet a deadline.
- **The report keeps where each result came from** and the numeric differences to a baseline. It claims no
  statistical significance and accepts nothing for the business. It holds only the type of an exception, so
  that no message or stack reaches it; an optional observer gets the exception itself.

## Consequences

Cases, rubrics, thresholds, the setup of a provider, the disclosure of data and the isolation of external
effects are the consumer's. There is no production host, scheduler, automatic retry, database of experiments
or recovery across processes. The
[package README](../../src/Gloaming.Evaluations/Gloaming.Evaluations/README.md) has the options and outcomes.
