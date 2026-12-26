namespace Gloaming.Evaluations;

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
