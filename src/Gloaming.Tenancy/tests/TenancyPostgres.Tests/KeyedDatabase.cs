using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Postgres.Tests;

// An application's own tables that only a policy keeps apart. The policy column is text or uuid, and
// in the later ones the database has a default for it, which EF uses for a value that was not set.
internal sealed class KeyedDatabase(DbContextOptions<KeyedDatabase> options) : DbContext(options)
{
    internal const string Setting = "consumer.tenant_id";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting(Setting);
        modelBuilder.HasDefaultSchema("workspace");
        modelBuilder
            .Entity<KeyedText>()
            .ToTable("keyed_text")
            .HasRlsPolicy(nameof(KeyedText.TenantKey));
        modelBuilder
            .Entity<KeyedUuid>()
            .ToTable("keyed_uuid")
            .HasRlsPolicy(nameof(KeyedUuid.TenantId));

        var defaulted = modelBuilder.Entity<KeyedDefault>();
        defaulted.ToTable("keyed_default").HasRlsPolicy(nameof(KeyedDefault.TenantKey));
        defaulted
            .Property(row => row.TenantKey)
            .HasDefaultValueSql($"current_setting('{Setting}', true)");

        var partitioned = modelBuilder.Entity<KeyedPartition>();
        partitioned.ToTable("keyed_partition").HasKey(row => new { row.TenantKey, row.Id });
        partitioned.HasRlsPolicy(nameof(KeyedPartition.TenantKey));
        partitioned
            .Property(row => row.TenantKey)
            .HasDefaultValueSql($"current_setting('{Setting}', true)");

        var uuid = modelBuilder.Entity<KeyedUuidDefault>();
        uuid.ToTable("keyed_uuid_default").HasRlsPolicy(nameof(KeyedUuidDefault.TenantId));
        uuid.Property(row => row.TenantId)
            .HasDefaultValueSql($"current_setting('{Setting}', true)::uuid");

        var backed = modelBuilder.Entity<KeyedBacked>();
        backed.ToTable("keyed_backed").HasRlsPolicy(nameof(KeyedBacked.TenantId));
        backed
            .Property(row => row.TenantId)
            .HasDefaultValueSql($"current_setting('{Setting}', true)::uuid");

        var sentinel = modelBuilder.Entity<KeyedSentinel>();
        sentinel.ToTable("keyed_sentinel").HasRlsPolicy(nameof(KeyedSentinel.TenantKey));
        sentinel
            .Property(row => row.TenantKey)
            .HasDefaultValueSql($"current_setting('{Setting}', true)")
            .HasSentinel(KeyedSentinel.Unset);
    }

    internal static Task<ProofDatabase> CreateProofAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    ) =>
        ProofDatabase.CreateAsync(
            postgres,
            ProvisionAsync,
            "ALL TABLES IN SCHEMA workspace",
            token
        );

    private static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
    {
        await using var database = new KeyedDatabase(
            new DbContextOptionsBuilder<KeyedDatabase>().UseNpgsql(proof.Admin).Options
        );
        await database.Database.EnsureCreatedAsync(token);
        await TenantRls.ApplyAsync(database, token);
    }
}
