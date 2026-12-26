using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations.Tests;

internal sealed record InlineCheck<TInput, TOutput>(
    string Id,
    string Version,
    IReadOnlyCollection<string> EvaluationMetricNames,
    Func<
        EvaluationObservation<TInput, TOutput>,
        EvaluationExecution,
        CancellationToken,
        ValueTask<EvaluationResult>
    > Evaluate,
    bool IsJudge = false
) : IEvaluationCheck<TInput, TOutput>
{
    public ValueTask<EvaluationResult> EvaluateAsync(
        EvaluationObservation<TInput, TOutput> observation,
        EvaluationExecution execution,
        CancellationToken cancellationToken
    ) => Evaluate(observation, execution, cancellationToken);
}
