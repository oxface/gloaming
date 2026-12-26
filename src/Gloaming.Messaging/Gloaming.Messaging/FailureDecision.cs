namespace Gloaming.Messaging;

/// <summary>Whether and when a message is tried again after a failed publication, or after a failed
/// handler whose local work has rolled back.</summary>
public abstract record FailureDecision
{
    private protected FailureDecision() { }

    /// <summary>Makes the message eligible again after a delay on the database clock.</summary>
    /// <param name="Delay">Nonnegative delay, measured on the database clock, before the message is eligible again; zero makes it eligible at once.</param>
    /// <param name="Code">Safe nonblank consumer reason of at most 128 characters; never exception text or payload.</param>
    public sealed record RetryAfter(TimeSpan Delay, string Code) : FailureDecision;

    /// <summary>Stops automatic attempts until an authorized redrive.</summary>
    /// <remarks>This cannot retract a message the transport already accepted.</remarks>
    /// <param name="Code">Safe nonblank consumer reason of at most 128 characters; never exception text or payload.</param>
    public sealed record DeadLetter(string Code) : FailureDecision;
}
