namespace Gloaming.EventSourcing;

/// <summary>The most events and stored envelope bytes of one page.</summary>
public sealed class FeedLimits
{
    /// <summary>The largest <see cref="MaxEvents"/> a page accepts.</summary>
    /// <remarks>Policy, not a database limit: a reader that wants more events reads more
    /// pages.</remarks>
    public const int MaxPageEvents = 4096;

    /// <summary>Sets the limits of a page.</summary>
    /// <param name="maxEvents">The most events a page returns, from 1 to
    /// <see cref="MaxPageEvents"/>.</param>
    /// <param name="maxPayloadBytes">The most stored envelope bytes a page returns, which the
    /// reader holds in memory. A page ends before an event that would exceed it, and a first event
    /// larger than it fails the read, so it must cover the largest envelope the sources can
    /// hold.</param>
    /// <exception cref="ArgumentOutOfRangeException">A limit is outside its range.</exception>
    public FeedLimits(int maxEvents, long maxPayloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEvents, MaxPageEvents);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadBytes, 1);

        MaxEvents = maxEvents;
        MaxPayloadBytes = maxPayloadBytes;
    }

    /// <summary>The most events a page returns.</summary>
    public int MaxEvents { get; }

    /// <summary>The most envelope bytes a page returns.</summary>
    /// <remarks>The bytes are the UTF-8 length of each envelope's JSON text as the database stores
    /// it. Keys and protocol metadata are not counted.</remarks>
    public long MaxPayloadBytes { get; }
}
