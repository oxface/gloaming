namespace Gloaming.Evaluations;

/// <summary>How an attempt ended.</summary>
/// <remarks>
/// When several apply, caller cancellation wins over a passed deadline, that over an exceeded
/// call budget, and that over an error.
/// </remarks>
public enum EvaluationStatus
{
    /// <summary>Every metric the checks declare passed.</summary>
    Passed = 1,

    /// <summary>
    /// The checks completed, and a declared metric failed or is missing or unusable.
    /// </summary>
    Failed = 2,

    /// <summary>
    /// The input factory, the target or a check threw, or a check returned a result the runner
    /// refuses.
    /// </summary>
    Error = 3,

    /// <summary>Caller cancellation stopped or prevented this attempt.</summary>
    Cancelled = 4,

    /// <summary>The attempt's deadline passed.</summary>
    TimedOut = 5,

    /// <summary>A wrapped chat call was refused because the run's call budget was spent.</summary>
    CallLimitReached = 6,
}
