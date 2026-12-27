namespace Gloaming.Evaluations;

/// <summary>One case of a suite: how to create its input, and what outcome is expected.</summary>
/// <remarks>
/// Expected values and captured dependencies must be safe to share between attempts.
/// </remarks>
/// <typeparam name="TInput">The input a target receives.</typeparam>
/// <typeparam name="TOutput">The typed outcome.</typeparam>
/// <param name="Id">Nonblank case ID, unique within the suite.</param>
/// <param name="CreateInput">
/// Called at most once per attempt, before the target runs, to create that attempt's input; clone
/// mutable input here.
/// </param>
/// <param name="Expected">The expected outcome, shared by every attempt of the case.</param>
/// <param name="Tags">
/// Optional nonblank, ordinally unique tags; a run includes the case only when it carries every tag
/// the run selects.
/// </param>
public sealed record EvaluationCase<TInput, TOutput>(
    string Id,
    Func<TInput> CreateInput,
    TOutput Expected,
    IReadOnlyList<string>? Tags = null
)
{
    /// <summary>The case's tags; empty when none were given.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Tags ?? [];

    /// <summary>Names the case without its input factory or expected outcome.</summary>
    /// <returns>The case ID.</returns>
    public override string ToString() =>
        $"{nameof(EvaluationCase<TInput, TOutput>)} {{ {nameof(Id)} = {Id} }}";
}
