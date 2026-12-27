using System.Text.Json;
using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations;

/// <summary>The outcome and evidence of one planned run of a case against a target.</summary>
/// <remarks>A report has one for every planned attempt, also one that never started.</remarks>
/// <typeparam name="TOutput">The target's typed output.</typeparam>
/// <param name="CaseId">The case's ID.</param>
/// <param name="TargetId">The target's ID.</param>
/// <param name="Repetition">The one-based repetition number.</param>
/// <param name="Status">The attempt's outcome.</param>
/// <param name="OutputAvailable">
/// Whether the target returned, which distinguishes a produced default or null value from no
/// output.
/// </param>
/// <param name="Output">
/// The target's output when <paramref name="OutputAvailable"/> is true; otherwise the default
/// value.
/// </param>
/// <param name="Metrics">
/// The <c>Microsoft.Extensions.AI.Evaluation</c> metrics accepted from the checks; partial when the
/// attempt stopped early, and can include metrics from a check whose result was then rejected.
/// </param>
/// <param name="Duration">The attempt's elapsed time, including its checks.</param>
/// <param name="ModelCalls">
/// The calls of wrapped chat clients that the budget allowed this attempt, including judges.
/// </param>
/// <param name="ErrorType">
/// The full type name of the exception that stopped the attempt, without its message or stack; null
/// when none did.
/// </param>
/// <param name="Artifacts">
/// The JSON evidence recorded through <see cref="EvaluationExecution.RecordArtifact"/>.
/// </param>
public sealed record EvaluationAttempt<TOutput>(
    string CaseId,
    string TargetId,
    int Repetition,
    EvaluationStatus Status,
    bool OutputAvailable,
    TOutput? Output,
    EvaluationResult Metrics,
    TimeSpan Duration,
    int ModelCalls,
    string? ErrorType,
    IReadOnlyDictionary<string, JsonElement> Artifacts
)
{
    /// <summary>Names the attempt without its output, metrics or artifacts.</summary>
    /// <returns>The case and target IDs, repetition and status.</returns>
    public override string ToString() =>
        $"{nameof(EvaluationAttempt<TOutput>)} {{ {nameof(CaseId)} = {CaseId}, {nameof(TargetId)} = {TargetId}, {nameof(Repetition)} = {Repetition}, {nameof(Status)} = {Status} }}";
}
