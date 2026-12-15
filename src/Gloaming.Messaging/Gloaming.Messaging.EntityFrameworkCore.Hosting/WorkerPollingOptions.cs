namespace Gloaming.Messaging.EntityFrameworkCore.Hosting;

/// <summary>Polling delays for an optional sequential inbox or outbox worker.</summary>
/// <param name="IdleDelay">Positive delay after no claimable work is found.</param>
/// <param name="FailureDelay">Positive delay after an attempt throws, which means no durable outcome is known.
/// A recorded failure is found work and waits for neither delay; unconfirmed failure accounting or completion
/// faults the worker instead. Durable retry eligibility is separate.</param>
public sealed record WorkerPollingOptions(TimeSpan IdleDelay, TimeSpan FailureDelay);
