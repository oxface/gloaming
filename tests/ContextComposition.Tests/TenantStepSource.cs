using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tenancy;

namespace Gloaming.ContextCompositionTests;

// The source of the PostgreSQL store README's "Tenancy and row security" section.
internal sealed class TenantStepSource(
    TenantInboxDatabase database,
    ITenantContextInitializer tenancy,
    TenantTurns turns
) : IInboxTransactionSource<TenantInboxDatabase>
{
    public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
    {
        tenancy.Initialize(TenantContext.ForTenant(turns.Next()));
        return new EfInboxTransactionSource<TenantInboxDatabase>(database).BeginAsync(
            cancellationToken
        );
    }

    public void VerifyInboxStep() =>
        new EfInboxTransactionSource<TenantInboxDatabase>(database).VerifyInboxStep();
}
