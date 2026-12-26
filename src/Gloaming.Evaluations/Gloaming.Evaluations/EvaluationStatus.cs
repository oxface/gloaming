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
