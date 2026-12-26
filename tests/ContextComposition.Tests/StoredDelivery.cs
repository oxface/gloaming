namespace Gloaming.ContextCompositionTests;

internal sealed record StoredDelivery(
    string TenantKey,
    bool Processed,
    long FailureCount,
    long Revision
);
