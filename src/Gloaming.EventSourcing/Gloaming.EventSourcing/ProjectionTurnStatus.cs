namespace Gloaming.EventSourcing;

/// <summary>The outcome of one projection turn. Failures and cancellation are thrown.</summary>
public enum ProjectionTurnStatus
{
    /// <summary>The turn advanced the checkpoint, with the output of the page it read; that page
    /// is empty when the turn only passed positions without events, as the first turn on an empty
    /// feed does. On the caller's transaction, commit it to keep both.</summary>
    Applied = 1,

    /// <summary>No events remained through the observed head and the checkpoint was already at
    /// it: the turn wrote nothing and needs no commit.</summary>
    NoWork = 2,

    /// <summary>The generation lock is held by another turn or activation; no reducer ran and
    /// nothing was written.</summary>
    Busy = 3,
}
