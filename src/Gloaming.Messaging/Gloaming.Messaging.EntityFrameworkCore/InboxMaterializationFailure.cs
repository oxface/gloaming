namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>A retained inbox delivery that could not be materialized. No handler was invoked.</summary>
/// <param name="SubscriptionKey">Receiver-selected processing lane.</param>
/// <param name="ProducerKey">Retained producer identity; it grants no authority.</param>
/// <param name="MessageId">Retained delivery identity.</param>
/// <param name="Exception">Original decoding or envelope validation error, not a durable diagnostic string.</param>
/// <param name="FailureCount">Proposed receipt-generation failures including this one.</param>
/// <param name="FailuresSinceRedrive">Proposed failures since the latest applied operator retry.</param>
public sealed record InboxMaterializationFailure(
    string SubscriptionKey,
    string ProducerKey,
    Guid MessageId,
    Exception Exception,
    long FailureCount,
    long FailuresSinceRedrive
);
