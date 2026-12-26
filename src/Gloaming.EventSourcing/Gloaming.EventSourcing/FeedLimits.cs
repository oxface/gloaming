namespace Gloaming.EventSourcing;

/// <summary>Bounds returned facts and their stored envelope bytes.</summary>
public sealed class FeedLimits
{
    /// <summary>The largest <see cref="MaxEvents"/> a page accepts.</summary>
    /// <remarks>Policy, not a database limit: a reader that wants more events reads more
    /// pages.</remarks>
    public const int MaxPageEvents = 4096;

    /// <summary>Validates one to 4096 events and at least one byte of stored envelopes.</summary>
    /// <param name="maxEvents">The most events a page returns.</param>
    /// <param name="maxPayloadBytes">The most stored envelope bytes a page returns, which the
    /// reader holds in memory. An event larger than this stops the read, so it must cover the
    /// largest envelope the sources can hold.</param>
    /// <exception cref="ArgumentOutOfRangeException">A bound is outside its range.</exception>
    public FeedLimits(int maxEvents, long maxPayloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEvents, MaxPageEvents);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadBytes, 1);

        MaxEvents = maxEvents;
        MaxPayloadBytes = maxPayloadBytes;
    }

    /// <summary>Maximum returned event count.</summary>
    public int MaxEvents { get; }

    /// <summary>Maximum total envelope bytes: the UTF-8 length of each envelope's JSON text as the
    /// database stores it. Keys and protocol metadata are not counted.</summary>
    public long MaxPayloadBytes { get; }
}
