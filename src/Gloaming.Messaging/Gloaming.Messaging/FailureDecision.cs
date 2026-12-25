namespace Gloaming.Messaging;

/// <summary>Consumer-selected eligibility after a failed publication, or after a failed handler
/// whose local work has rolled back.</summary>
public abstract record FailureDecision
{
    private protected FailureDecision() { }

    /// <summary>Defer by a nonnegative database-clock delay, recording a safe nonblank code of at most 128 characters.</summary>
    /// <param name="Delay">Nonnegative delay, measured on the database clock, before the message is eligible again; zero makes it eligible at once.</param>
    /// <param name="Code">Safe nonblank consumer reason of at most 128 characters; never exception text or payload.</param>
    public sealed record RetryAfter(TimeSpan Delay, string Code) : FailureDecision;

    /// <summary>Exclude retained work from automatic attempts until an authorized redrive. This
    /// cannot retract a message the transport already accepted.</summary>
    /// <param name="Code">Safe nonblank consumer reason of at most 128 characters; never exception text or payload.</param>
    public sealed record DeadLetter(string Code) : FailureDecision;
}
