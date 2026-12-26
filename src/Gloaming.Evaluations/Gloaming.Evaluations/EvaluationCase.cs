namespace Gloaming.Evaluations;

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
