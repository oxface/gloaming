using Microsoft.EntityFrameworkCore;

namespace Gloaming.Persistence.EntityFrameworkCore.Tests;

// Runs the tenant guard as the save coordinator does, without a database: one change-detection
// pass, then the guard with automatic detection suspended. Saves through the coordinator are
// proven in Persistence.Tests.
internal static class CoordinatedGuard
{
    internal static void ValidateDetectedTenantChanges<TTenant>(
        this DbContext context,
        Func<TTenant> requireTenant
    )
        where TTenant : notnull
    {
        var tracker = context.ChangeTracker;
        bool autoDetect = tracker.AutoDetectChangesEnabled;
        tracker.DetectChanges();
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            context.ValidateTenantChanges(requireTenant);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }
}
