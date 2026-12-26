namespace Gloaming.Evaluations;

/// <summary>Typed business evidence supplied to a check without fabricating a chat conversation.</summary>
/// <param name="Input">The input the attempt's target received.</param>
/// <param name="Actual">The target's output.</param>
/// <param name="Expected">The case's expected outcome.</param>
public sealed record EvaluationObservation<TInput, TOutput>(
    TInput Input,
    TOutput Actual,
    TOutput Expected
);
