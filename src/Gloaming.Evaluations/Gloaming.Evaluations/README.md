# Gloaming.Evaluations

Runs typed cases against the implementations that you choose, scores each result with your checks, and returns a report.

## When to use it

- You compare versions of a prompt, a model or an agent with each other or with ordinary code, on the same cases.
- You want such a comparison in a test or a console program, with a limit on attempts, time and model calls.
- You want to score results again that you recorded earlier.

It is no production host for workflows and no scheduler. The cases, the expected results, the quality scale and the
decision to accept an implementation are yours.

## Install

```bash
dotnet add package Gloaming.Evaluations
```

It brings `Microsoft.Extensions.AI.Evaluation`, whose metrics and evaluators it uses, and no model client.

## Example

```csharp
var suite = new EvaluationSuite<Request, Outcome>(
    "documents.review", DatasetVersion: "reviews-v3",
    [new("refine-description", () => new Request("Refine it"), expectedOutcome, ["review"])],
    [new ReviewContract(), new FactualityJudge(judgeEvaluator)]);

var report = await EvaluationRunner.RunAsync(
    suite,
    [new RulesTarget(), new AgentTarget(chatClient)],
    new EvaluationRunOptions
    {
        BaselineTargetId = "rules",
        Repetitions = 3,
        MaxConcurrency = 2,
        MaxModelCalls = 12,
        IncludeJudges = true,
        AttemptTimeout = TimeSpan.FromMinutes(2),
    },
    cancellationToken: cancellationToken);

await report.WriteJsonAsync(stream, cancellationToken: cancellationToken);
```

`RulesTarget` and `AgentTarget` implement `IEvaluationTarget<Request, Outcome>`, and `ReviewContract` and `FactualityJudge`
implement `IEvaluationCheck<Request, Outcome>`.

## Guides

- [Targets, cases and checks](#targets-cases-and-checks), [what runs](#what-runs) and [when a metric passes](#when-a-metric-passes).
- [Limiting model calls](#limiting-model-calls) and [the end of an attempt](#the-end-of-an-attempt).
- [The report](#the-report).
- [Workflow evaluations](../samples/WorkflowEvaluationDemo/README.md): a complete program, with the HTML report of
  `Microsoft.Extensions.AI.Evaluation`.

## Targets, cases and checks

You write ordinary classes and pass instances of them; nothing is discovered or resolved from a container.

- **A target** produces a result from an input. It has an ID, a version, a kind and metadata such as the version of the
  prompt and the name of the model. It creates and disposes what an attempt needs, such as a scope, a workflow graph or an
  agent session, inside `ExecuteAsync`.
- **A case** has an ID, a function that creates its input, the expected result and tags. The function runs anew for each
  attempt, so copy an input there that a target could change. All attempts share the expected result, so it must not change,
  or be safe to share.
- **A check** compares the result with the expected one and returns metrics. It declares the names of all its metrics;
  no two checks may declare the same. It can call an `IEvaluator` with the chat messages that you give it.
- **A judge** is a check with `IsJudge` set, usually one that asks a model. It runs only with `IncludeJudges`, and after
  the other checks. A judge can't turn a failed check into a pass.

A metric that fails doesn't stop the checks after it; an exception does. The runner reads the names and versions once,
before the first attempt, and compares IDs and names exactly, with their case. `MaxConcurrency` above 1 runs your
functions, targets, checks and observer at the same time, so they must allow that. They must not leave work running when
they return, or keep the `EvaluationExecution` that they got.

## What runs

A run makes one attempt for each case, target and repetition. `CaseIds` and `TargetIds` choose by ID, and `Tags` keeps the
cases that have all the given tags.

| Option | Unless you set it | Allowed |
| --- | --- | --- |
| `Repetitions` | 1 | From 1 |
| `MaxConcurrency` | 1 | From 1 |
| `MaxOperations`, the most attempts of a run | 1000 | From 1 |
| `AttemptTimeout`, for the target and the checks together | 5 minutes | Above 0, up to about 49 days |
| `MaxModelCalls`, for the whole run | 0 | From 0 |

The runner checks all this before it calls an input function, a target or a check. A blank or repeated ID or metric name, an
unknown ID, a selection without a case, target or check, and more attempts than `MaxOperations` throw an
`ArgumentException`.

## When a metric passes

An attempt passes when every metric that its checks declare is there and passes:

- It has an interpretation that isn't marked as failed, with a rating that `EvaluationRating` defines, other than
  `Unknown` and `Inconclusive`.
- None of its diagnostics is an error.
- A `BooleanMetric` is `true`, a `StringMetric` isn't null, and a `NumericMetric` is a finite number.

The interpretation decides whether a number is good enough. The runner has no threshold of its own: a rating of `Poor`
that isn't marked as failed passes, and a metric without an interpretation fails. A metric that no check declared, or one
under another name than its own, makes the attempt an error.

`EvaluationGate.Passed(result, expectedMetrics)` applies the same rule to a result from elsewhere, such as one that an
evaluator returned in a test:

```csharp
EvaluationResult result = await evaluator.EvaluateAsync(
    messages, response, chatConfiguration, cancellationToken: cancellationToken);
result.Interpret(metric => metric is NumericMetric { Value: >= 4 }
    ? new(EvaluationRating.Good, failed: false)
    : new(EvaluationRating.Unacceptable, failed: true));
Assert.True(EvaluationGate.Passed(result, evaluator.EvaluationMetricNames));
```

It ignores metrics that you don't list, and an empty list never passes.

## Limiting model calls

Wrap each chat client with `execution.WrapChatClient(client)`, in targets and in judges. All wrapped clients of a run share
`MaxModelCalls`, also between attempts that run at the same time. With 0, every wrapped call is refused.

- **A call counts when it is let through,** also when it then fails. A streamed response counts once for each time that it
  is read.
- **Wrap the client that sends the request,** below tool loops and retries, so that each request counts. Retries inside
  that client are not seen.
- **A refused call throws `EvaluationCallLimitException`** and doesn't reach the client. The attempt ends as
  `CallLimitReached`, even when your code catches the exception.
- **The wrapper also passes on the cancellation of the attempt,** and disposing it disposes the client.
- **Your client gets a token that the wrapper links** from the token of the call, the one that you
  give to `WithCancellation` for a streamed response, and the one of the attempt. When the client
  ends with an `OperationCanceledException` that names the linked token, you get one with your
  token, and the client's is the inner exception. When several tokens are cancelled, it names the
  first of them in that order.
- **Everything else that the client throws reaches you as it is,** also after you cancelled, and a
  response that completes is returned. A cancelled call stays counted. It can have reached the
  model, so the cancellation doesn't tell that nothing happened.

This is a safety limit for development, not a bill or a token quota. A client that you don't wrap and other calls that cost
money are not limited. With several attempts at once, it isn't fixed which of them gets the last calls.

## The end of an attempt

| Status | Meaning |
| --- | --- |
| `Passed`, `Failed` | The checks completed, and every declared metric passed, or not. |
| `Error` | The input function, the target or a check threw, or a check returned a metric that it didn't declare. |
| `CallLimitReached` | A wrapped call was refused. |
| `TimedOut` | `AttemptTimeout` passed. |
| `Cancelled` | You cancelled the run, before or during the attempt. |

When several apply, the lower one in the table counts. An `OperationCanceledException` of your own code is an `Error` as
long as neither you nor the timeout cancelled.

- **An exception ends its attempt, and the other attempts go on.** The report keeps the metrics up to then and the type of
  the exception, but not its message. To see the exception, pass an `IEvaluationFailureObserver`. An exception from the
  observer fails the run, once the attempts that are running have ended.
- **Cancelling returns a report, not an exception.** No further attempt starts, and the report lists every planned one. A
  token that is cancelled before the call has the same effect.
- **A timeout and a cancellation only signal.** The runner waits for your target and checks and for their cleanup, so code
  that ignores its token can hold the run up without a limit.
- **Nothing is retried or undone.** What an attempt changed in a database or through a tool is yours to clean up.

## The report

`EvaluationReport<TOutput>` has the attempts in a fixed order, whatever order they ended in. Each has its status, result,
metrics, duration, number of wrapped calls, and the JSON that your code added with `execution.RecordArtifact(name, value)`;
a name can be used once in an attempt. `OutputAvailable` tells a result that is null from none.

- **With `BaselineTargetId`,** the report compares each other target with that one, for the same case and repetition. It
  has both statuses and, when both attempts passed or failed, a difference for each numeric metric that both have: the
  other target's value minus the baseline's, left out where that isn't a finite number. It names no winner and says nothing
  about statistical significance.
- **The versions and the kind are what you state.** `Deterministic`, `Fixture`, `Recorded` and `Live` only say where results
  come from. A fixture proves nothing about a real model, and nothing stops it from calling one.
- **Results and artifacts can hold sensitive text.** Who sees a report and how long it is kept is yours to decide.

`WriteJsonAsync` writes the report to your stream, as `FormatVersion` 1. A number that isn't finite throws unless your
serializer options allow it. The shape of your own types and of the metrics isn't part of that version, and there is no
reader for older reports.

## Not supported

- Storing reports and comparing runs over time.
- Reports in the HTML and JSON formats of `Microsoft.Extensions.AI.Evaluation`. The
  [sample](../samples/WorkflowEvaluationDemo/DocumentEvaluations.cs) writes them from recorded agent messages.
- Continuing a run after the process ended, and spreading one over several machines.
