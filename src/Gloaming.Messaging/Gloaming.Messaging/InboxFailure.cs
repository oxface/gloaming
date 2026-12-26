namespace Gloaming.Messaging;

/// <summary>A failed processing attempt, as the failure policy receives it.</summary>
/// <remarks>The counts include this failure and are stored only if the step records it.</remarks>
/// <param name="SubscriptionKey">The subscription the delivery was processed for.</param>
/// <param name="Message">The stored envelope, unchanged; its metadata grants no authority.</param>
/// <param name="Exception">Original processing error, not a durable diagnostic string.</param>
/// <param name="FailureCount">Confirmed failures in this receipt generation including this one.</param>
/// <param name="FailuresSinceRedrive">Confirmed failures since the latest applied operator redrive.</param>
public sealed record InboxFailure(
    string SubscriptionKey,
    IncomingMessage Message,
    Exception Exception,
    long FailureCount,
    long FailuresSinceRedrive
);
