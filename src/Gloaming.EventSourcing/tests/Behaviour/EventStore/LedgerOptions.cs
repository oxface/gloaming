using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Carries the provider harness on a ledger context's options. It changes no EF service.
public sealed class LedgerOptions(TestDatabase provider) : IDbContextOptionsExtension
{
    private readonly TestDatabase _harness = provider;

    private DbContextOptionsExtensionInfo? _info;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) { }

    public void Validate(IDbContextOptions options) { }

    public static TestDatabase Provider(DbContextOptions options) =>
        options.FindExtension<LedgerOptions>()?._harness
        ?? throw new InvalidOperationException("Open the ledger context with UseLedger.");

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension)
        : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => string.Empty;

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) { }
    }
}
