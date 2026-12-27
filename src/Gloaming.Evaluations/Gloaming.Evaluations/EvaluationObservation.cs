namespace Gloaming.Evaluations;

/// <summary>
/// What one attempt gives a check to score: its input, its output and the expectation.
/// </summary>
/// <typeparam name="TInput">The input the target received.</typeparam>
/// <typeparam name="TOutput">The typed outcome.</typeparam>
/// <param name="Input">The input the attempt's target received.</param>
/// <param name="Actual">The target's output.</param>
/// <param name="Expected">The case's expected outcome.</param>
public sealed record EvaluationObservation<TInput, TOutput>(
    TInput Input,
    TOutput Actual,
    TOutput Expected
)
{
    /// <summary>Names the type without the input or either outcome.</summary>
    /// <returns>The type name; an observation has no identifying member.</returns>
    public override string ToString() => nameof(EvaluationObservation<TInput, TOutput>);
}
