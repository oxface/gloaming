namespace Gloaming.Messaging;

/// <summary>A failed publication, as the failure policy receives it.</summary>
/// <remarks>The counts include this failure and are stored only if the dispatcher records
/// it.</remarks>
/// <param name="Message">The stored envelope, unchanged; its metadata grants no authority.</param>
/// <param name="Exception">The original publisher exception, or a <see cref="TimeoutException"/> wrapping the
/// cancellation when publication outlasted three quarters of the lease; acceptance may already have occurred.</param>
/// <param name="FailureCount">Publisher and rebuild failures over the message's lifetime, including
/// this one.</param>
/// <param name="FailuresSinceRedrive">Such failures since the latest applied operator
/// redrive.</param>
public sealed record OutboxFailure(
    OutgoingMessage Message,
    Exception Exception,
    long FailureCount,
    long FailuresSinceRedrive
);
