namespace Gloaming.Evaluations;

/// <summary>Where a target's output comes from.</summary>
/// <remarks>It says nothing about whether the target uses agents.</remarks>
public enum EvaluationExecutionKind
{
    /// <summary>Ordinary deterministic execution.</summary>
    Deterministic = 1,

    /// <summary>Execution against scripted fixtures.</summary>
    Fixture = 2,

    /// <summary>Scoring previously recorded output.</summary>
    Recorded = 3,

    /// <summary>Execution against live dependencies.</summary>
    Live = 4,
}
