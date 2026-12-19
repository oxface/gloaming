using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations;

/// <summary>
/// A consumer-owned check returning native metrics, shaped like the native <see cref="IEvaluator"/>
/// but scoring typed evidence instead of a chat conversation. The runner reads its identity and
/// metric names once, before any attempt. Judge checks run only when explicitly selected.
/// </summary>
/// <typeparam name="TInput">The case input the target received.</typeparam>
/// <typeparam name="TOutput">The target's typed output.</typeparam>
public interface IEvaluationCheck<TInput, TOutput>
{
    /// <summary>Nonblank check ID, unique within the suite.</summary>
    string Id { get; }

    /// <summary>Nonblank check version, recorded in the report.</summary>
    string Version { get; }

    /// <summary>
    /// The nonempty native metric names this check declares, unique across the suite. Each must be
    /// returned for the attempt to pass, and returning an undeclared name is an execution error.
    /// </summary>
    IReadOnlyCollection<string> EvaluationMetricNames { get; }

    /// <summary>Whether this is a judge check, which runs only when judges are selected and after the deterministic checks.</summary>
    bool IsJudge { get; }

    /// <summary>Scores one attempt's observation and returns its native metrics.</summary>
    /// <param name="observation">The attempt's input, the target's output and the case's expected outcome.</param>
    /// <param name="execution">The attempt's execution state: chat-call budget and artifacts.</param>
    /// <param name="cancellationToken">Signals caller cancellation or the attempt deadline.</param>
    ValueTask<EvaluationResult> EvaluateAsync(
        EvaluationObservation<TInput, TOutput> observation,
        EvaluationExecution execution,
        CancellationToken cancellationToken
    );
}
