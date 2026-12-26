using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

internal sealed class RlsGuard<TContext>(PostgresTenantInterceptor<TContext> interceptor)
    : ISaveCapability<TContext>
    where TContext : DbContext
{
    public string Key => TenantRlsModelBuilderExtensions.CapabilityKey;

    public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

    public void Run(TContext context) => interceptor.ValidateSave(context);
}
