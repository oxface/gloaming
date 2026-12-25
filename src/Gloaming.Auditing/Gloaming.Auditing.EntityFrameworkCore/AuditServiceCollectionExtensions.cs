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

    private sealed class AuditGuard<TContext> : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => AuditModelMetadata.CapabilityKey;

        public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

        public void Run(TContext context) => ValidateAuditChanges(context);
    }

    // Reads tracked state only, and doesn't cover raw SQL, bulk writes or omitted staging.
    private static void ValidateAuditChanges(DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        foreach (var tracked in database.ChangeTracker.Entries<AuditRecord>())
        {
            if (tracked.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException(
                    "Tracked audit records cannot be edited or deleted."
                );

            // An attempt that failed or rolled back leaves its audit added. A retry, or a later save
            // of the same context, would otherwise store it without the change it describes.
            if (
                tracked.State == EntityState.Added
                && tracked.Entity.StagingTransaction is { } staging
                && !ReferenceEquals(staging, CallerTransaction.FindOpen(database))
            )
                throw new InvalidOperationException(
                    "Save audits in the active native transaction that staged them."
                );
        }
    }
}
