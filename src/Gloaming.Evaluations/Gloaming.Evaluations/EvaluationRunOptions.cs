namespace Gloaming.Evaluations;

/// <summary>Chooses what a run runs, and bounds it.</summary>
/// <remarks>
/// <see cref="EvaluationRunner.RunAsync{TInput, TOutput}"/> validates the values. The runner
/// creates no chat clients, retries nothing and sets no threshold of acceptance.
/// </remarks>
public sealed record EvaluationRunOptions
{
    /// <summary>The IDs of the cases to run; empty runs all.</summary>
    /// <remarks>A blank, repeated or unknown ID is refused.</remarks>
    public IReadOnlyList<string> CaseIds { get; init; } = [];

    /// <summary>The tags a case must all carry to run.</summary>
    /// <remarks>A blank or repeated tag is refused.</remarks>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The IDs of the targets to run; empty runs all.</summary>
    /// <remarks>A blank, repeated or unknown ID is refused.</remarks>
    public IReadOnlyList<string> TargetIds { get; init; } = [];

    /// <summary>How many times each case runs against each target.</summary>
    /// <remarks>At least 1.</remarks>
    public int Repetitions { get; init; } = 1;

    /// <summary>The most attempts that run at the same time.</summary>
    /// <remarks>
    /// From 1 to 64. Input factories (<see cref="EvaluationCase{TInput, TOutput}.CreateInput"/>),
    /// targets, checks and observers must be safe for the chosen number.
    /// </remarks>
    public int MaxConcurrency { get; init; } = 1;

    /// <summary>The most attempts a run may plan.</summary>
    /// <remarks>
    /// At least 1. A larger matrix is refused before any input, target or check runs.
    /// </remarks>
    public int MaxOperations { get; init; } = 1000;

    /// <summary>The time one attempt's target and checks have together.</summary>
    /// <remarks>
    /// Positive and at most 4,294,967,294 milliseconds. The deadline cancels the attempt's token;
    /// the runner still awaits the target and checks, so code that ignores the token runs on.
    /// </remarks>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The most calls of wrapped chat clients in the whole run, including judges'.
    /// </summary>
    /// <remarks>Not negative. Zero, the default, refuses every wrapped call.</remarks>
    public int MaxModelCalls { get; init; }

    /// <summary>Whether judge checks run.</summary>
    /// <remarks>It does not configure the judges' chat clients.</remarks>
    public bool IncludeJudges { get; init; }

    /// <summary>The target that the report compares the other targets with, if any.</summary>
    /// <remarks>It must be one of the targets that run.</remarks>
    public string? BaselineTargetId { get; init; }
}
