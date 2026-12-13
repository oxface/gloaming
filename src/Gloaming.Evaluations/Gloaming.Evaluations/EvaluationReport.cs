using System.Text.Json;
using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations;

/// <summary>Explicit execution outcomes; missing scores and execution errors cannot pass.</summary>
public enum EvaluationStatus
{
    /// <summary>All required native metrics passed.</summary>
    Passed = 1,

    /// <summary>Completed checks failed or omitted required usable metrics.</summary>
    Failed = 2,

    /// <summary>A callback threw or returned invalid evidence.</summary>
    Error = 3,

    /// <summary>Caller cancellation stopped or prevented this attempt.</summary>
    Cancelled = 4,

    /// <summary>The cooperative attempt deadline elapsed.</summary>
    TimedOut = 5,

    /// <summary>A wrapped model call exceeded the shared run cap.</summary>
    CallLimitReached = 6,
}

/// <summary>Stable identity and evidence for one selected matrix cell, including unstarted cancellations.</summary>
/// <param name="CaseId">The case's ID.</param>
/// <param name="TargetId">The target's ID.</param>
/// <param name="Repetition">The one-based repetition number.</param>
/// <param name="Status">The attempt's outcome.</param>
/// <param name="OutputAvailable">Whether the target returned, which distinguishes a produced default or null value from no output.</param>
/// <param name="Output">The target's output when <paramref name="OutputAvailable"/> is true; otherwise the default value.</param>
/// <param name="Metrics">The native metrics accepted from the checks; partial when the attempt stopped early, and can include metrics from a check whose result was then rejected.</param>
/// <param name="Duration">The attempt's elapsed time, including its checks.</param>
/// <param name="ModelCalls">The wrapped physical chat calls admitted for this attempt, including judges.</param>
/// <param name="ErrorType">The full type name of the exception that stopped the attempt, without its message or stack; null when none did.</param>
/// <param name="Artifacts">The JSON evidence recorded through <see cref="EvaluationExecution.RecordArtifact"/>.</param>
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
);

/// <summary>Selected target provenance. Metadata such as prompt/model/options versions is consumer-owned.</summary>
/// <param name="Id">The target's ID.</param>
/// <param name="Version">The target's implementation version.</param>
/// <param name="Kind">The provenance of the target's evidence.</param>
/// <param name="Metadata">A copy of the target's metadata; empty when it supplied none.</param>
public sealed record EvaluationTargetInfo(
    string Id,
    string Version,
    EvaluationExecutionKind Kind,
    IReadOnlyDictionary<string, string> Metadata
);

/// <summary>Selected native metric/check provenance.</summary>
/// <param name="Id">The check's ID.</param>
/// <param name="Version">The check's version.</param>
/// <param name="MetricNames">The native metric names the check declares.</param>
/// <param name="IsJudge">Whether the check is a judge.</param>
public sealed record EvaluationCheckInfo(
    string Id,
    string Version,
    IReadOnlyList<string> MetricNames,
    bool IsJudge
);

/// <summary>Paired numeric deltas have no built-in direction or acceptance threshold.</summary>
/// <param name="CaseId">The case both attempts ran.</param>
/// <param name="Repetition">The one-based repetition both attempts share.</param>
/// <param name="BaselineTargetId">The selected baseline target's ID.</param>
/// <param name="TargetId">The compared target's ID.</param>
/// <param name="BaselineStatus">The baseline attempt's outcome.</param>
/// <param name="TargetStatus">The compared attempt's outcome.</param>
/// <param name="NumericDeltas">Finite target-minus-baseline differences of the numeric metrics both attempts report with a value, by metric name; empty unless both attempts passed or failed.</param>
public sealed record EvaluationComparison(
    string CaseId,
    int Repetition,
    string BaselineTargetId,
    string TargetId,
    EvaluationStatus BaselineStatus,
    EvaluationStatus TargetStatus,
    IReadOnlyDictionary<string, double> NumericDeltas
);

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
