namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Regeneration outcome after native attempt cleanup. Failures and cancellation are
/// thrown.</summary>
public enum AggregateRegenerationStatus
{
    /// <summary>Commit was acknowledged.</summary>
    Completed = 1,

    /// <summary>The requested stream was not found in the admitted scope; nothing was written.</summary>
    NotFound = 2,

    /// <summary>Recognized competing-writer conflicts exhausted the selected attempt budget;
    /// nothing was written.</summary>
    Conflict = 3,
}
