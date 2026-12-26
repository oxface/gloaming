using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations;

/// <summary>A consumer's check that scores one attempt with evaluation metrics.</summary>
/// <remarks>
/// It is shaped like <see cref="IEvaluator"/> of <c>Microsoft.Extensions.AI.Evaluation</c> but
/// scores typed values instead of a chat conversation. The runner reads its identity and metric
/// names once, before any attempt. A judge check runs only when the run includes judges.
/// </remarks>
/// <typeparam name="TInput">The case input the target received.</typeparam>
/// <typeparam name="TOutput">The target's typed output.</typeparam>
public interface IEvaluationCheck<TInput, TOutput>
{
    /// <summary>Nonblank check ID, unique within the suite.</summary>
    string Id { get; }

    /// <summary>Nonblank check version, recorded in the report.</summary>
    string Version { get; }

    /// <summary>The metric names the check declares.</summary>
    /// <remarks>
    /// Not empty, and unique across the suite. Each must be returned for the attempt to pass, and
    /// returning an undeclared name is an execution error.
    /// </remarks>
    IReadOnlyCollection<string> EvaluationMetricNames { get; }

    /// <summary>Whether this is a judge check.</summary>
    /// <remarks>A judge runs only when the run includes judges, after the other checks.</remarks>
    bool IsJudge { get; }

    /// <summary>Scores one attempt and returns its metrics.</summary>
    /// <param name="observation">
    /// The attempt's input, the target's output and the case's expected outcome.
    /// </param>
    /// <param name="execution">The attempt's state: the chat-call budget and artifacts.</param>
    /// <param name="cancellationToken">Signals caller cancellation or the attempt deadline.</param>
    /// <returns>The result, holding only declared metrics, each under its own name.</returns>
    ValueTask<EvaluationResult> EvaluateAsync(
        EvaluationObservation<TInput, TOutput> observation,
        EvaluationExecution execution,
        CancellationToken cancellationToken
    );
}
