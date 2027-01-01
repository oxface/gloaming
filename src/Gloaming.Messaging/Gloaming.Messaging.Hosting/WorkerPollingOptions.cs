namespace Gloaming.Messaging.Hosting;

/// <summary>Polling delays for an optional sequential outbox, inbox, due-intent or recurring-intent
/// worker.</summary>
public sealed record WorkerPollingOptions
{
    // Below the longest delay that Task.Delay accepts, so it never refuses an admitted delay.
    private const int MaxDelayMilliseconds = int.MaxValue;

    /// <summary>The delay after an attempt finds no claimable work, or after a whole round in
    /// which a due-intent worker released nothing or a recurring-intent worker left no more
    /// work.</summary>
    /// <remarks>Greater than zero and at most <see cref="int.MaxValue"/> milliseconds; 100
    /// milliseconds by default. Registering a worker checks it. A worker waits at least 1
    /// millisecond.</remarks>
    public TimeSpan IdleDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>The delay after an attempt that threw, or that published or processed nothing and
    /// recorded a failure in a worker with a batch size above 1.</summary>
    /// <remarks>Greater than zero and at most <see cref="int.MaxValue"/> milliseconds; 1 second by
    /// default. Registering a worker checks it. A worker waits at least 1 millisecond. Unconfirmed failure accounting or outbox completion
    /// throws: it is logged as critical and waits this delay too. A dispatcher can also throw an
    /// exception of the host's logger or of a telemetry listener after it has recorded the outcome.
    /// Any other recorded failure is found work, and the next attempt starts at once. When a stored
    /// message is tried again is a separate setting.</remarks>
    public TimeSpan FailureDelay { get; init; } = TimeSpan.FromSeconds(1);

    // Checks both delays for a registration's argument. A positive delay keeps the loop from
    // spinning.
    internal void Admit(string paramName)
    {
        Admit(IdleDelay, nameof(IdleDelay), paramName);
        Admit(FailureDelay, nameof(FailureDelay), paramName);
    }

    private static void Admit(TimeSpan delay, string setting, string paramName)
    {
        if (delay <= TimeSpan.Zero || delay.TotalMilliseconds > MaxDelayMilliseconds)
            throw new ArgumentOutOfRangeException(
                paramName,
                delay,
                $"{setting} must be greater than zero and at most {MaxDelayMilliseconds} milliseconds."
            );
    }
}
