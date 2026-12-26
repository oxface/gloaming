namespace Gloaming.Evaluations;

/// <summary>The provenance of execution evidence, independent of whether its implementation uses agents.</summary>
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
