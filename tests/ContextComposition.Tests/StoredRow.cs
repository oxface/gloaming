namespace Gloaming.ContextCompositionTests;

internal sealed record StoredRow(
    Guid MessageId,
    string TenantKey,
    long Attempts,
    bool Leased,
    bool Dispatched
);
