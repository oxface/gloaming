using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations;

/// <summary>A consumer-owned versioned dataset and native metric checks, independent of execution technology.</summary>
/// <param name="Id">Nonblank suite ID, recorded in the report.</param>
/// <param name="DatasetVersion">Nonblank consumer-supplied version of the cases, recorded in the report.</param>
/// <param name="Cases">The cases; IDs are nonblank and ordinally unique.</param>
/// <param name="Checks">The checks; IDs and declared metric names are nonblank and ordinally unique across the suite.</param>
public sealed record EvaluationSuite<TInput, TOutput>(
    string Id,
    string DatasetVersion,
    IReadOnlyList<EvaluationCase<TInput, TOutput>> Cases,
    IReadOnlyList<EvaluationCheck<TInput, TOutput>> Checks
);

/// <summary>Creates fresh input for each attempt. Expected values and captured dependencies must be safe to share.</summary>
/// <param name="Id">Nonblank case ID, unique within the suite.</param>
/// <param name="CreateInput">Called at most once per attempt, before the target runs, to create that attempt's input; clone mutable input here.</param>
/// <param name="Expected">The expected outcome, shared by every attempt of the case.</param>
/// <param name="Tags">Optional nonblank, ordinally unique tags; a run includes the case only when it carries every tag the run selects.</param>
public sealed record EvaluationCase<TInput, TOutput>(
    string Id,
    Func<TInput> CreateInput,
    TOutput Expected,
    IReadOnlyList<string>? Tags = null
);

/// <summary>An explicitly selected implementation. The callback owns fresh application scopes and their disposal.</summary>
/// <param name="Id">Nonblank target ID, unique among the run's targets.</param>
/// <param name="Version">Nonblank implementation version, recorded in the report.</param>
/// <param name="Kind">The provenance of the target's evidence.</param>
/// <param name="ExecuteAsync">Produces the output from the attempt's input, execution and cancellation token.</param>
/// <param name="Metadata">Optional consumer provenance, such as prompt, model or options versions; keys and values are nonblank.</param>
public sealed record EvaluationTarget<TInput, TOutput>(
    string Id,
    string Version,
    EvaluationExecutionKind Kind,
    Func<TInput, EvaluationExecution, CancellationToken, ValueTask<TOutput>> ExecuteAsync,
    IReadOnlyDictionary<string, string>? Metadata = null
);

/// <summary>The provenance of execution evidence, independent of whether its implementation uses agents.</summary>
public enum EvaluationExecutionKind
{
    /// <summary>Ordinary deterministic execution.</summary>
    Deterministic = 1,

    /// <summary>Execution against scripted fixtures.</summary>
    Fixture = 2,

    /// <summary>Scoring previously recorded output.</summary>
    Recorded = 3,

    /// <summary>Execution against live dependencies.</summary>
    Live = 4,
}

/// <summary>Typed business evidence supplied to a check without fabricating a chat conversation.</summary>
/// <param name="Input">The input the attempt's target received.</param>
/// <param name="Actual">The target's output.</param>
/// <param name="Expected">The case's expected outcome.</param>
public sealed record EvaluationObservation<TInput, TOutput>(
    TInput Input,
    TOutput Actual,
    TOutput Expected
);

/// <summary>A consumer-owned check returning native metrics. Judge checks run only when explicitly selected.</summary>
/// <param name="Id">Nonblank check ID, unique within the suite.</param>
/// <param name="Version">Nonblank check version, recorded in the report.</param>
/// <param name="MetricNames">The nonempty native metric names this check declares, unique across the suite; each must be returned for the attempt to pass, and returning an undeclared name is an execution error.</param>
/// <param name="EvaluateAsync">Scores an observation and returns its native metrics.</param>
/// <param name="IsJudge">Whether this is a judge check, which runs only when judges are selected and after the deterministic checks.</param>
public sealed record EvaluationCheck<TInput, TOutput>(
    string Id,
    string Version,
    IReadOnlyList<string> MetricNames,
    Func<
        EvaluationObservation<TInput, TOutput>,
        EvaluationExecution,
        CancellationToken,
        ValueTask<EvaluationResult>
    > EvaluateAsync,
    bool IsJudge = false
);
