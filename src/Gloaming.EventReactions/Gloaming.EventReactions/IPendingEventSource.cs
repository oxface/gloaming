namespace Gloaming.EventReactions;

/// <summary>Returns the event buffers that a dispatch takes events from besides its sink.</summary>
/// <remarks>The dispatcher calls <see cref="Collect"/> again on every wave, so a buffer added while
/// reactions run is collected in the next wave. No buffer is discovered: events in a buffer that
/// the source omits are not dispatched.</remarks>
public interface IPendingEventSource
{
    /// <summary>Returns the buffers to take events from in this wave.</summary>
    /// <remarks>Their order does not matter: events run in the order they were raised, across all
    /// buffers. A buffer returned twice is taken once.</remarks>
    /// <returns>The buffers in any order, or an empty sequence.</returns>
    IEnumerable<PendingEvents> Collect();
}
