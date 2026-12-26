using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Registers the save guard for this capability with the save coordinator.</summary>
public static class AuditServiceCollectionExtensions
{
    /// <summary>Registers the audit save guard for one context and installs the save coordinator that runs it.</summary>
    public static IServiceCollection AddAuditSaveGuard<TContext>(this IServiceCollection services)
        where TContext : DbContext => services.AddSaveCapability<TContext, AuditGuard<TContext>>();
}
