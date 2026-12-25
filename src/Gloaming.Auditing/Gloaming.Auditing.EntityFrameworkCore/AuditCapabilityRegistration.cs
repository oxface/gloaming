using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Registers the save guard for this capability with the save coordinator.</summary>
public static class AuditCapabilityRegistration
{
    /// <summary>Registers the audit save guard for one context and installs the save coordinator that runs it.</summary>
    public static IServiceCollection AddAuditValidation<TContext>(this IServiceCollection services)
        where TContext : DbContext => services.AddSaveCapability<TContext, AuditGuard<TContext>>();

    private sealed class AuditGuard<TContext> : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => AuditModelMetadata.CapabilityKey;

        public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

        public void Run(TContext context) => context.ValidateAuditChanges();
    }
}
