# Typed evaluation runner

Versioned consumer-owned cases and checks run against explicitly selected typed targets.
This optional .NET 11 package depends on native `Microsoft.Extensions.AI.Evaluation`,
without MAF, EF, Hosting, native reporting or a model vendor. The resolved package's dependency
metadata specifies its Evaluation minimum. Use it for ordinary code, chat
clients, agents, workflows with or without agents, and re-scoring recorded outputs.

## Explicit composition

```csharp
var suite = new EvaluationSuite<Request, Outcome>(
    "documents.review", datasetVersion,
    cases,     // ID, fresh input factory, typed expected outcome, optional tags
    [new ReviewContract(), new FactualityJudge(judgeEvaluator)]); // IEvaluationCheck<Request, Outcome>

var report = await EvaluationRunner.RunAsync(suite,
    [new RulesTarget(), new AgentWorkflowTarget(model)],         // IEvaluationTarget<Request, Outcome>
    new EvaluationRunOptions
    {
        CaseIds = ["refine-description"],
        BaselineTargetId = "rules",
        Repetitions = 3,
        MaxConcurrency = 2,
        MaxModelCalls = 12,
        AttemptTimeout = TimeSpan.FromMinutes(2),
    }, cancellationToken: token);
await report.WriteJsonAsync(callerOwnedStream, cancellationToken: token);
```

Each `IEvaluationTarget<TInput,TOutput>` has an ID, implementation version, evidence kind,
metadata (empty when there is none), and an async typed `ExecuteAsync`. Each
`IEvaluationCheck<TInput,TOutput>` has an ID, version, its declared `EvaluationMetricNames`, a
judge flag and an async `EvaluateAsync`, the same shape as the native `IEvaluator` but over typed
evidence. Both are ordinary consumer classes that can take their dependencies in a constructor;
the runner reads each one's identity and metric names once, before any attempt. The consumer
explicitly selects the suite for its workflow and supplies a target for each implementation being
compared. No registry, DI discovery, CLI, provider factory or universal workflow abstraction is
imposed.

`EvaluationCase<TInput,TOutput>` calls its input factory once for each attempt; use it to
clone mutable input. Expected outcomes and captured callback dependencies must be immutable
or safe to share. Targets create/dispose fresh application contexts, native workflow graphs,
agent sessions and other operation resources inside `ExecuteAsync`. The runner creates fresh
`EvaluationExecution` state per attempt; it creates no application DI scopes or transactions.
User callbacks/checks must support the selected concurrency. It awaits their disposal before
reporting completion; callbacks must not start untracked work or retain execution state.

## Matrix and native checks

The selected case × target × repetition matrix is validated before any input/operation/check
callback runs. IDs and declared metrics are nonblank, unique and ordinal. Unknown case/target
IDs fail; selected tags are conjunctive. An empty selection or a matrix exceeding `MaxOperations`
fails. Defaults: one repetition, concurrency one (configurable 1–64), maximum 1000 attempts,
five-minute cooperative attempt deadline and zero wrapped model calls.

Each selected check receives typed input, actual and expected output, the attempt execution
and its cancellation token. It returns native `EvaluationResult`; checks retain native metric
names, diagnostics, interpretations and serialization. The suite declares unique metric names
across all its checks. Undeclared/mismatched identities are execution errors. Missing required
metrics, missing/failed/unknown/inconclusive/undefined interpretations, error diagnostics,
false/null boolean values, null string values and null/nonfinite numeric values cannot pass.
Native interpretations define numeric acceptance; the runner imposes no quality scale,
business threshold or improvement direction. The runner judges each attempt's metrics against
its checks' declared metric names with the public `EvaluationGate.Passed`, described below.
The check's `EvaluateAsync` can call a native `IEvaluator` with explicitly supplied chat
evidence/context.

Deterministic checks run before judge checks. Judges are omitted unless `IncludeJudges` is
explicitly true, and selected checks run even when an earlier completed metric failed.
Judge clients/rubrics/calibration and expected negative controls remain consumer-owned.
Judges cannot turn failed deterministic checks into a passing attempt. Exceptions stop that
attempt's remaining checks, retain partial evidence, and do not stop unrelated attempts.

## Judging a standalone result

`EvaluationGate.Passed(result, expectedMetrics)` applies the runner's pass rule to an
`EvaluationResult` produced outside a run, such as one returned directly by a native
evaluator in a test:

```csharp
EvaluationResult result = await evaluator.EvaluateAsync(messages, response, chatConfiguration,
    cancellationToken: token);
result.Interpret(metric => metric is NumericMetric { Value: >= 4 }
    ? new(EvaluationRating.Good, failed: false)
    : new(EvaluationRating.Unacceptable, failed: true));
Assert.True(EvaluationGate.Passed(result, evaluator.EvaluationMetricNames));
```

It returns `true` only when the expected list is nonempty and every expected metric is present
and passes. A metric passes when its interpretation is present and not failed, its rating is
defined and neither `Unknown` nor `Inconclusive`, and none of its diagnostics is an error. A
`BooleanMetric` must also be `true`, a `StringMetric` non-null and a `NumericMetric` finite.
Metrics that are not expected are ignored, and an empty expected list never passes. The gate
reads only the interpretation's `Failed` flag and rating, with no threshold of its own. A metric
that its evaluator left uninterpreted fails; `Interpret`, as above, applies the consumer's own
threshold to native metrics.

## Actual chat-call budget

Wrap each physical generation/judge `IChatClient` with `execution.WrapChatClient(client)`.
The wrapper shares one atomic run cap and counts each admitted nonstreaming request or
stream enumeration, including failed requests. Put it immediately above the physical
transport, below tool loops or retry layers, so every physical attempt is counted. A transport
with hidden retries is outside that guarantee. The wrapper links the attempt token even
when caller code omits a provider token. Disposing it disposes the wrapped client.

Zero `MaxModelCalls` rejects a wrapped call before transport. Exhaustion marks the attempt
`CallLimitReached` even when callback code catches the limit exception. Concurrent attempts
cannot exceed the shared cap; judges and generation spend the same budget. Scripted chat
clients consume this cap too: counts describe admitted chat calls, not billed requests.
This is a developer execution bound, not billing, token quotas or authorization. Arbitrary
callbacks, unwrapped clients, hidden transport retries and nonchat tools are not intercepted.
No credentials are loaded and no live client is constructed by the library.

## Lifecycle, reports and comparison

An attempt returns `Passed`, `Failed`, `Error`, `Cancelled`, `TimedOut` or `CallLimitReached`.
`OutputAvailable` distinguishes a produced default/null value from no output. Setup errors
throw before execution; callback exceptions become ledger entries with exception type only,
without raw exception text/stack. To see the cause, pass an `IEvaluationFailureObserver` to
`RunAsync`: the runner calls its `OnFailure` with the case, target, repetition and the exception
itself for every attempt that stopped with an exception, whatever status the attempt then
records, so the developer can log details the ledger omits. Under `MaxConcurrency` above 1 it can
run concurrently. An exception from the observer fails the run after the attempts already running
finish. The runner never retries. A callback's independent
`OperationCanceledException` is an error unless the caller/attempt token was cancelled.

Cancellation signals active operations, stops admitting callback work and returns the complete
planned ledger, including cancelled unstarted attempts. It does not throw caller cancellation
after admission. Deadlines/cancellation are cooperative: the runner awaits callbacks and their
cleanup, so code ignoring cancellation can delay completion indefinitely. It never abandons
running application scopes to meet a wall-clock limit. Caller cancellation takes precedence
over timeout, then call-limit exhaustion, then callback error. No retained artifact is a claim
that external effects rolled back. Callers own isolation and cleanup of databases/tools.

`EvaluationReport<TOutput>` records execution/dataset identity, selected options, target
implementation/metadata versions, selected checks/versions, typed outcomes, native metrics,
duration, chat-call counts and explicit caller-recorded JSON artifacts. Suite/check IDs and
versions, dataset hashes, prompt/model/options versions and recorded-output provenance must
be supplied honestly by the consumer. `Deterministic`, `Fixture`, `Recorded` and `Live` kinds
identify evidence; fixtures do not establish live model quality or prevent unwrapped calls.
Caller-selected output/artifacts may contain sensitive content; callers own report disclosure,
retention and serializer options. Artifacts are cloned and names must be unique per attempt.

An explicitly selected baseline is paired by case/repetition with each other selected target.
Comparisons retain both statuses and finite shared numeric candidate-minus-baseline deltas
for completed scored attempts. They supply no statistical significance, acceptance policy or
automatic winner. Ledger order is deterministic regardless of completion order; concurrency
does not promise execution order or a fixed distribution of shared budget among attempts.

`WriteJsonAsync` writes format version 1 to a caller-owned stream. It preserves native metric
serialization and typed consumer payloads, without a compatibility promise for arbitrary custom
types, serializers or future native metric schemas. The ledger has no historical
migration/old-reader guarantee. Custom output/metric serializers require their own proof.
Nonfinite native values need suitable caller JSON number handling if retained in JSON.

Native Microsoft HTML/JSON chat reporting remains optional consumer composition. The
[sample projection](../samples/WorkflowEvaluationDemo/DocumentEvaluations.cs) uses actual
recorded agent conversations and leaves ordinary typed outcomes in the general ledger; it
does not invent chat messages for nonchat execution. No automatic report storage, provider,
background hosting, distributed scheduler, process recovery or experiment database is included.
