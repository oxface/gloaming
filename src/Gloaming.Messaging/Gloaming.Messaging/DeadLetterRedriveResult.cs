namespace Gloaming.Messaging;

/// <summary>Operator redrive outcome of one dead letter in the caller's transaction.</summary>
public enum DeadLetterRedriveResult
{
    /// <summary>Dead-letter state cleared and eligibility written for the unchanged retained
    /// message.</summary>
    Redriven = 1,

    /// <summary>Missing/invisible, wrong lane, completed, not dead-lettered or stale state; no
    /// transition applied.</summary>
    NotApplied = 2,
}
