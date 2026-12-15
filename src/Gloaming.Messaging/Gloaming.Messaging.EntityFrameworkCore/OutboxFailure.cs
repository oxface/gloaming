namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>A publisher exception with proposed durable counts including this observation.</summary>
/// <param name="Message">The unchanged retained envelope; metadata grants no authority.</param>
/// <param name="Exception">The original publisher exception, or a <see cref="TimeoutException"/> wrapping the
/// cancellation when publication outlasted three quarters of the lease; acceptance may already have occurred.</param>
/// <param name="FailureCount">Lifetime committed publisher and rebuild failure observations, including this one.</param>
/// <param name="FailuresSinceRedrive">Such observations since the latest applied operator retry.</param>
public sealed record OutboxFailure(
    OutgoingMessage Message,
    Exception Exception,
    long FailureCount,
    long FailuresSinceRedrive
);
