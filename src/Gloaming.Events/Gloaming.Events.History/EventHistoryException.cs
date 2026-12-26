namespace Gloaming.Events.History;

/// <summary>A stream's history failed an integrity check.</summary>
/// <remarks>It names no stream; the caller knows which history it passed.</remarks>
public sealed class EventHistoryException : Exception
{
    /// <summary>Reports a history that breaks an integrity rule.</summary>
    /// <param name="reason">The rule that failed.</param>
    /// <param name="expectedVersion">The version that was expected, or null when none
    /// applies.</param>
    /// <param name="observedVersion">The version that was found, or null when none applies.</param>
    public EventHistoryException(
        EventHistoryFailure reason,
        long? expectedVersion,
        long? observedVersion
    )
        : base("The event history range failed integrity validation.")
    {
        Reason = reason;
        ExpectedVersion = expectedVersion;
        ObservedVersion = observedVersion;
    }

    /// <summary>The rule that the history broke.</summary>
    public EventHistoryFailure Reason { get; }

    /// <summary>The version that was expected, or null when a recorded time goes back.</summary>
    public long? ExpectedVersion { get; }

    /// <summary>The version at which the history failed.</summary>
    /// <remarks>When a recorded time goes back, it is the version with the earlier time. When the
    /// history ends before the range does, it is the last version reached, which is the version
    /// before the range if there is no position at all.</remarks>
    public long? ObservedVersion { get; }
}
