namespace Gloaming.Events.History;

/// <summary>A history integrity failure; the consumer attaches its stream identity.</summary>
public sealed class EventHistoryException : Exception
{
    /// <summary>Reports a history range that violates an integrity rule.</summary>
    /// <param name="reason">The integrity rule that failed.</param>
    /// <param name="expectedVersion">The expected stream position, or null when none applies.</param>
    /// <param name="observedVersion">The supplied stream position, or null when none applies.</param>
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

    /// <summary>The integrity rule that the supplied history violated.</summary>
    public EventHistoryFailure Reason { get; }

    /// <summary>The expected stream position when the failure concerns a version boundary.</summary>
    public long? ExpectedVersion { get; }

    /// <summary>The supplied stream position associated with the integrity failure.</summary>
    public long? ObservedVersion { get; }
}
