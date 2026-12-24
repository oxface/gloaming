namespace Gloaming.Messaging.Hosting;

/// <summary>Polling delays for an optional sequential inbox or outbox worker.</summary>
public sealed record WorkerPollingOptions
{
    /// <summary>Positive delay after no claimable work is found; 100 milliseconds by default.</summary>
    public TimeSpan IdleDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Positive delay after an attempt throws, which means no durable outcome is known; 1 second by
    /// default.</summary>
    /// <remarks>Unconfirmed failure accounting or outbox completion is such an exception: it is logged as
    /// critical and waits this delay too. A committed, recorded failure is found work and waits for neither
    /// delay. Durable retry eligibility is separate.</remarks>
    public TimeSpan FailureDelay { get; init; } = TimeSpan.FromSeconds(1);
}
