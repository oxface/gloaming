namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The outcome of one regeneration.</summary>
/// <remarks>Failures and cancellation are thrown.</remarks>
public enum AggregateRegenerationStatus
{
    /// <summary>The database acknowledged the commit of the rebuilt state.</summary>
    Completed = 1,

    /// <summary>The attempt's scope found no stream with the ID; nothing was written.</summary>
    NotFound = 2,

    /// <summary>Every attempt lost to another writer of the stream; nothing was written.</summary>
    Conflict = 3,
}
