using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.EntityFrameworkCore.Sqlite;

// Brings StrictTablesCall into EF's internal services, so that a model shows whether the options of
// its context have UseSqliteStrictTables.
internal sealed class StrictTablesOptionsExtension : IDbContextOptionsExtension
{
    public DbContextOptionsExtensionInfo Info => new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) =>
        new EntityFrameworkServicesBuilder(services).TryAdd<
            IConventionSetPlugin,
            StrictTablesCall
        >();

    public void Validate(IDbContextOptions options) { }

    // The extension has no settings, so any two contexts that have it can share their services.
    private sealed class ExtensionInfo(IDbContextOptionsExtension extension)
        : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "using strict SQLite Messaging tables ";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) =>
            debugInfo["Gloaming:UseSqliteStrictTables"] = "1";
    }
}
