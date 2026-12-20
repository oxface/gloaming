namespace Gloaming.Messaging.Hosting;

/// <summary>Polling delays for an optional sequential inbox or outbox worker.</summary>
/// <param name="IdleDelay">Positive delay after no claimable work is found.</param>
/// <param name="FailureDelay">Positive delay after an attempt throws, which means no durable outcome is known.
/// Unconfirmed failure accounting or outbox completion is such an exception: it is logged as critical and
/// waits this delay too. A committed, recorded failure is found work and waits for neither delay. Durable
/// retry eligibility is separate.</param>
public sealed record WorkerPollingOptions(TimeSpan IdleDelay, TimeSpan FailureDelay);
