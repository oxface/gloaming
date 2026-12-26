namespace Gloaming.EventSourcing;

/// <summary>The outcome of one generation activation. Failures and cancellation are
/// thrown.</summary>
public enum ActivationStatus
{
    /// <summary>The active pointer now names the candidate. On the caller's transaction, commit it
    /// to keep the change.</summary>
    Activated = 1,

    /// <summary>The candidate was already active; nothing was written.</summary>
    AlreadyActive = 2,

    /// <summary>The candidate still has retained events to consume; nothing was written.</summary>
    NotCaughtUp = 3,

    /// <summary>The active pointer differs from the expected one; nothing was written.</summary>
    Conflict = 4,

    /// <summary>The candidate's generation lock is held by a turn or another activation; nothing
    /// was written.</summary>
    Busy = 5,
}
