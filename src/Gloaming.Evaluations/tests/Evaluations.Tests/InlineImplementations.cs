using Gloaming.Evaluations;
using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations.Tests;

// Test-local implementations that keep each case's target or check behaviour inline. Records, so a
// case can derive a variant with `with`.
internal sealed record InlineTarget<TInput, TOutput>(
    string Id,
    string Version,
    EvaluationExecutionKind Kind,
    Func<TInput, EvaluationExecution, CancellationToken, ValueTask<TOutput>> Execute
) : IEvaluationTarget<TInput, TOutput>
{
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>();

    public ValueTask<TOutput> ExecuteAsync(
        TInput input,
        EvaluationExecution execution,
        CancellationToken cancellationToken
    ) => Execute(input, execution, cancellationToken);
}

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
