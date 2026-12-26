namespace Gloaming.Evaluations;

/// <summary>
/// One attempt compared with the baseline's attempt of the same case and repetition.
/// </summary>
/// <remarks>
/// The differences have no direction of improvement and no threshold of acceptance.
/// </remarks>
/// <param name="CaseId">The case both attempts ran.</param>
/// <param name="Repetition">The one-based repetition both attempts share.</param>
/// <param name="BaselineTargetId">The baseline target's ID.</param>
/// <param name="TargetId">The compared target's ID.</param>
/// <param name="BaselineStatus">The baseline attempt's outcome.</param>
/// <param name="TargetStatus">The compared attempt's outcome.</param>
/// <param name="NumericDeltas">
/// Finite target-minus-baseline differences of the numeric metrics both attempts report with a
/// value, by metric name; empty unless both attempts passed or failed.
/// </param>
public sealed record EvaluationComparison(
    string CaseId,
    int Repetition,
    string BaselineTargetId,
    string TargetId,
    EvaluationStatus BaselineStatus,
    EvaluationStatus TargetStatus,
    IReadOnlyDictionary<string, double> NumericDeltas
);
