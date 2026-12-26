namespace Gloaming.Samples.Wholesale.Inventory.Contracts;

/// <summary>Delivery identity and admitted process metadata; retries retain these values and the original payload.</summary>
public sealed record ReservationDelivery(
    Guid MessageId,
    string OrganizationKey,
    Guid OrderId,
    Guid? CauseMessageId,
    string? TraceParent = null,
    string? TraceState = null
);
