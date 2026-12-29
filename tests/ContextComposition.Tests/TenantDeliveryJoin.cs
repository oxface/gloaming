using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tenancy;

namespace Gloaming.ContextCompositionTests;

// The join of the PostgreSQL store README's "Tenancy and row security" section.
internal sealed class TenantDeliveryJoin(
    TenantInboxDatabase database,
    ITenantContextInitializer tenancy
) : IInboxTransactionJoin<TenantInboxDatabase>
{
    public Task JoinAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        tenancy.Initialize(TenantContext.ForTenant(Admit(delivery.Message)));
        return new EfInboxTransactionJoin<TenantInboxDatabase>(database).JoinAsync(
            delivery,
            cancellationToken
        );
    }

    private static TenantId Admit(IncomingMessage message) =>
        new(
            message.TenantKey
                ?? throw new InvalidOperationException(
                    $"Message {message.MessageId} has no tenant."
                )
        );
}
