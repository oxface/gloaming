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
    IReadOnlyList<IEvaluationCheck<TInput, TOutput>> Checks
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
)
{
    /// <summary>The case's tags; empty when none were given.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Tags ?? [];
}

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
