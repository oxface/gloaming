namespace Gloaming.Evaluations;

/// <summary>The identity of a check that a run applied, as the report records it.</summary>
/// <param name="Id">The check's ID.</param>
/// <param name="Version">The check's version.</param>
/// <param name="MetricNames">The metric names the check declares.</param>
/// <param name="IsJudge">Whether the check is a judge.</param>
public sealed record EvaluationCheckInfo(
    string Id,
    string Version,
    IReadOnlyList<string> MetricNames,
    bool IsJudge
);
