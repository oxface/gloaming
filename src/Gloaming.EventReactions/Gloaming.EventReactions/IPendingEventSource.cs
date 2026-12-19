namespace Gloaming.EventReactions;

/// <summary>
/// Selects the buffers a dispatch drains alongside its operation sink. The dispatcher calls
/// <see cref="Collect"/> again on every wave, so a buffer added while reactions run is collected
/// in the next wave. No buffer is discovered: one this source omits is not drained.
/// </summary>
public interface IPendingEventSource
{
    /// <summary>
    /// Returns the buffers to drain in this wave, in any order; occurrences are drained in capture
    /// order across all of them, and a buffer returned twice is drained once.
    /// </summary>
    IEnumerable<PendingEvents> Collect();
}
