using System.Text.Json;

namespace Gloaming.Evaluations;

/// <summary>A typed run ledger. Callers own storage/disclosure and any business acceptance thresholds.</summary>
/// <param name="ExecutionId">A new unique ID for this run.</param>
/// <param name="SuiteId">The suite's ID.</param>
/// <param name="DatasetVersion">The suite's dataset version.</param>
/// <param name="StartedAt">The UTC time before the first attempt started.</param>
/// <param name="CompletedAt">The UTC time after every attempt and its cleanup completed.</param>
/// <param name="Options">A validated copy of the run's options.</param>
/// <param name="Targets">The selected targets.</param>
/// <param name="Checks">The selected checks, deterministic checks before judges.</param>
/// <param name="Attempts">One entry per planned case, target and repetition, in deterministic order regardless of completion order.</param>
/// <param name="Comparisons">The baseline pairings; empty when no baseline was selected.</param>
/// <param name="ModelCalls">The wrapped physical chat calls admitted across the run.</param>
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
    /// <summary>The JSON ledger schema version; it does not version consumer payloads or native metrics.</summary>
    public int FormatVersion => 1;

    /// <summary>True only when every planned attempt passed.</summary>
    public bool Passed =>
        Attempts.Count > 0 && Attempts.All(x => x.Status == EvaluationStatus.Passed);

    /// <summary>Writes typed outputs, native metrics and caller-selected artifacts to a caller-owned stream.</summary>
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
