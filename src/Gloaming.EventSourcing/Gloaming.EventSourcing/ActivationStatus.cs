namespace Gloaming.EventSourcing;

/// <summary>The outcome of one generation activation.</summary>
/// <remarks>Failures and cancellation are thrown.</remarks>
public enum ActivationStatus
{
    /// <summary>The active pointer now names the candidate.</summary>
    /// <remarks>On the caller's transaction, commit it to keep the change.</remarks>
    Activated = 1,

    /// <summary>The candidate was already active; nothing was written.</summary>
    AlreadyActive = 2,

    /// <summary>The feed holds events after the candidate's checkpoint; nothing was
    /// written.</summary>
    NotCaughtUp = 3,

    /// <summary>The active pointer differs from the expected one; nothing was written.</summary>
    Conflict = 4,

    /// <summary>The candidate's generation lock is held by a turn or another activation; nothing
    /// was written.</summary>
    Busy = 5,
}
