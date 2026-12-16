namespace Gloaming.Messaging.Hosting;

/// <summary>Polling delays for an optional sequential inbox or outbox worker.</summary>
/// <param name="IdleDelay">Positive delay after no claimable work is found.</param>
/// <param name="FailureDelay">Positive delay after an attempt throws, which means no durable outcome is known.
/// A committed, recorded failure is found work and waits for neither delay. Unconfirmed failure accounting
/// (including an inbox delegate throwing after the step returns FailureRecorded) or unconfirmed outbox
/// completion faults the worker instead. Durable retry eligibility is separate.</param>
public sealed record WorkerPollingOptions(TimeSpan IdleDelay, TimeSpan FailureDelay);
