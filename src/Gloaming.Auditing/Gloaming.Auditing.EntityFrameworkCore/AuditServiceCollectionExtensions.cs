using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Registers the audit save guard.</summary>
public static class AuditServiceCollectionExtensions
{
    /// <summary>
    /// Registers the audit save guard for one context and installs the save coordinator that runs
    /// it.
    /// </summary>
    /// <typeparam name="TContext">The context that stages and saves audit entries.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddAuditSaveGuard<TContext>(this IServiceCollection services)
        where TContext : DbContext => services.AddSaveCapability<TContext, AuditGuard<TContext>>();
}
