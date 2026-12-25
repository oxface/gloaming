using System.Reflection;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.EntityFrameworkCore;

/// <summary>Registers the save guard for this capability with the save coordinator.</summary>
public static class TenantOwnershipServiceCollectionExtensions
{
    /// <summary>Registers the ownership save guard for one context and installs the save coordinator that runs it.</summary>
    /// <remarks>
    /// Each tenant-owned write is checked against the operation tenant that the entity's ownership
    /// filter reads: the context member the filter compares the owner with, read on the saving
    /// context, whatever its accessibility. The key type is each ownership property's CLR type.
    /// Repeated registration for a context is ignored.
    /// </remarks>
    /// <typeparam name="TContext">The saving context.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddTenantOwnershipSaveGuard<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext =>
        services.AddSaveCapability<TContext, OwnershipGuard<TContext>>();

    private sealed class OwnershipGuard<TContext> : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => TenantOwnershipMetadata.CapabilityKey;

        public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

        public void Run(TContext context) => ValidateTenantChanges(context);
    }

    // Checks the model's ownership once and validates the detected tenant-owned writes against the
    // operation tenant, which it reads from the context member each entity's ownership filter
    // compares; it does not fill values, query stored ownership, save, commit or retry.
    private static void ValidateTenantChanges(DbContext context)
    {
        var ownerships = TenantOwnershipMetadata.ValidateModel(context.Model);
        Dictionary<MemberInfo, object>? tenants = null;
        foreach (EntityEntry entry in context.ChangeTracker.Entries())
        {
            if (
                entry.State
                is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)
            )
            {
                continue;
            }
            if (!ownerships.TryGetValue(entry.Metadata, out var ownership))
                continue;

            IProperty property = ownership.Property;
            // Each member is read once per save, and only for a tenant-owned write.
            tenants ??= [];
            if (!tenants.TryGetValue(ownership.TenantMember, out object? tenant))
            {
                tenant = TenantOwnershipMetadata.ReadTenant(ownership, context, entry.Metadata)
                    ?? throw TenantOwnershipMetadata.Invalid(
                        entry.Metadata,
                        property.Name,
                        "The required operation tenant is null."
                    );
                tenants.Add(ownership.TenantMember, tenant);
            }

            PropertyEntry owner = entry.Property(property);
            object? current = owner.CurrentValue;
            object? original = owner.OriginalValue;
            if (current is null || (entry.State != EntityState.Added && original is null))
            {
                throw Failure(TenantOwnershipFailure.MissingOwner, "Supply the owner explicitly.");
            }
            if (
                entry.State != EntityState.Added
                && !property.GetValueComparer().Equals(current, original)
            )
            {
                throw Failure(
                    TenantOwnershipFailure.OwnershipChanged,
                    "Ordinary writes cannot change ownership."
                );
            }
            if (
                !property.GetValueComparer().Equals(current, tenant)
                || (
                    entry.State != EntityState.Added
                    && !property.GetValueComparer().Equals(original, tenant)
                )
            )
            {
                throw Failure(
                    TenantOwnershipFailure.ForeignOwner,
                    "The entry does not belong to the operation tenant."
                );
            }

            TenantOwnershipException Failure(TenantOwnershipFailure reason, string detail) =>
                new(reason, entry.Metadata.Name, property.Name, detail);
        }
    }
}
