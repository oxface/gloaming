using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.Conventions;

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

    [Fact]
    public void AuditMapping_KeyAndIndex_AreNamedAfterTheTable()
    {
        var provider = new SqliteDatabase(new SqliteFixture());
        using var database = AuditDatabase.Open(provider, provider.UnreachableConnection);

        var entity = database.Model.FindEntityType(typeof(AuditRecord))!;

        Assert.Equal("pk_accepted_log", Assert.Single(entity.GetKeys()).GetName());
        Assert.Equal(
            "ix_accepted_log_subject_timeline",
            Assert.Single(entity.GetIndexes()).GetDatabaseName()
        );
    }

    // The limit counts bytes, so the longer name has as many characters as the longest one.
    [Fact]
    public void AuditMapping_NameOverTheProvidersLimit_IsRefused()
    {
        NpgsqlConventionSetBuilder
            .CreateModelBuilder()
            .ConfigureAudit("operations", new string('t', 43));

        var exception = Assert.Throws<ArgumentException>(() =>
            NpgsqlConventionSetBuilder
                .CreateModelBuilder()
                .ConfigureAudit("operations", new string('t', 42) + "é")
        );
        Assert.Equal("table", exception.ParamName);
    }
}
