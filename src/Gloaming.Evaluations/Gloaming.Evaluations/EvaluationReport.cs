using System.Text.Json;

namespace Gloaming.Evaluations;

/// <summary>The record of one run: what was run and what every attempt did.</summary>
/// <remarks>The caller owns its storage and disclosure, and any threshold of acceptance.</remarks>
/// <typeparam name="TOutput">The targets' typed output.</typeparam>
/// <param name="ExecutionId">A new unique ID for this run.</param>
/// <param name="SuiteId">The suite's ID.</param>
/// <param name="DatasetVersion">The suite's dataset version.</param>
/// <param name="StartedAt">The UTC time before the first attempt started.</param>
/// <param name="CompletedAt">The UTC time after every attempt and its cleanup completed.</param>
/// <param name="Options">A validated copy of the run's options.</param>
/// <param name="Targets">The targets that ran.</param>
/// <param name="Checks">The checks that applied, deterministic checks before judges.</param>
/// <param name="Attempts">
/// One entry per planned case, target and repetition, in deterministic order regardless of
/// completion order.
/// </param>
/// <param name="Comparisons">
/// The baseline pairings; empty when the options name no baseline.
/// </param>
/// <param name="ModelCalls">
/// The calls of wrapped chat clients that the budget allowed across the run.
/// </param>
public sealed record EvaluationReport<TOutput>(
    string ExecutionId,
    string SuiteId,
    string DatasetVersion,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    EvaluationRunOptions Options,
    IReadOnlyList<EvaluationTargetInfo> Targets,
    IReadOnlyList<EvaluationCheckInfo> Checks,
    IReadOnlyList<EvaluationAttempt<TOutput>> Attempts,
    IReadOnlyList<EvaluationComparison> Comparisons,
    int ModelCalls
)
{
    /// <summary>The version of the report's JSON shape.</summary>
    /// <remarks>It does not version consumer payloads or evaluation metrics.</remarks>
    public int FormatVersion => 1;

    /// <summary>Whether the report has attempts and every one passed.</summary>
    public bool Passed =>
        Attempts.Count > 0 && Attempts.All(x => x.Status == EvaluationStatus.Passed);

    /// <summary>Writes the report as JSON to a stream the caller owns.</summary>
    /// <remarks>
    /// The JSON holds the typed outputs, the evaluation metrics and the recorded artifacts.
    /// </remarks>
    /// <param name="destination">The stream to write to.</param>
    /// <param name="serializerOptions">
    /// The serializer options; <see cref="JsonSerializerOptions.Web"/> when null.
    /// </param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the report is written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="destination"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The report holds a number that is not finite, and the options do not allow writing it.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The stream cannot be written, or a value's type cannot be serialized.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the report was
    /// written. An exception that <paramref name="destination"/> throws gets out as it is, also
    /// after a cancellation.</exception>
    public Task WriteJsonAsync(
        Stream destination,
        JsonSerializerOptions? serializerOptions = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(destination);

        return JsonSerializer.SerializeAsync(
            destination,
            this,
            serializerOptions ?? JsonSerializerOptions.Web,
            cancellationToken
        );
    }
}
