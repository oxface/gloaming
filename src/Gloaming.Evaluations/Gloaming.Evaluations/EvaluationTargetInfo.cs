namespace Gloaming.Evaluations;

/// <summary>The identity of a target that a run ran, as the report records it.</summary>
/// <param name="Id">The target's ID.</param>
/// <param name="Version">The target's implementation version.</param>
/// <param name="Kind">Where the target's output comes from.</param>
/// <param name="Metadata">
/// A copy of the target's metadata, such as prompt or model versions; empty when it supplied none.
/// </param>
public sealed record EvaluationTargetInfo(
    string Id,
    string Version,
    EvaluationExecutionKind Kind,
    IReadOnlyDictionary<string, string> Metadata
);
