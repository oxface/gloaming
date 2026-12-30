using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.Tests;

public sealed class AuditStagingTests
{
    [Fact]
    public void AuditMapping_WithoutATableName_MapsToAuditEntries()
    {
        var model = new ModelBuilder();

        model.ConfigureAudit("operations");

        var entity = model.Model.FindEntityType(typeof(AuditRecord))!;
        Assert.Equal("operations", entity.GetSchema());
        Assert.Equal("audit_entries", entity.GetTableName());
    }

    [Fact]
    public void AuditStaging_WithoutAnAuditModelOrATransaction_IsRejectedBeforeConnecting()
    {
        // SQLite supplies the EF model; no file is created.
        var provider = new SqliteDatabase(new SqliteFixture());
        string unreachable = provider.UnreachableConnection;
        using var bare = new BareDatabase(
            provider.Use(new DbContextOptionsBuilder<BareDatabase>(), unreachable).Options
        );
        Assert.Throws<InvalidOperationException>(() => new EfAudit<BareDatabase>(bare));
        using var mapped = AuditDatabase.Open(provider, unreachable);
        Assert.Throws<InvalidOperationException>(() =>
            new EfAudit<AuditDatabase>(mapped).Stage(AuditConsumer.Entry())
        );
        Assert.Empty(mapped.ChangeTracker.Entries());
    }
}
