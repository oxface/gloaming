using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Postgres.Tests;

// Executable adopting consumer: a second context of the notes' module under the same setting, on
// its own table, that joins the notes transaction so that both writes commit or roll back together.
internal sealed class JournalDatabase(
    DbContextOptions<JournalDatabase> options,
    ITenantContextAccessor tenancy
) : DbContext(options)
{
    internal const string Tables = "workspace.\"Owned Notes\", workspace.journal";

    internal string RequiredPartition => tenancy.Current.RequireTenant().Value;
    internal DbSet<JournalEntry> Entries => Set<JournalEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var entries = modelBuilder.Entity<JournalEntry>();
        entries.ToTable("journal", "workspace");
        entries.HasKey(row => row.Id);
        entries.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        entries.Property(row => row.Partition).HasColumnName("partition_key");
        entries.Property(row => row.Text).HasColumnName("text");
        entries
            .HasTenantOwnership(row => row.Partition, () => RequiredPartition, "PartitionScope")
            .HasRls();
        modelBuilder.HasRlsSetting(ProofDatabase.Setting);
    }

    internal static Task<ProofDatabase> CreateProofAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    ) => ProofDatabase.CreateAsync(postgres, ProvisionAsync, Tables, token);

    // Provisioning lane, no runtime interceptors: the notes table and its policy first, then the
    // journal table beside it, one row per tenant, and its policy under the same setting.
    private static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
    {
        await ProofDatabase.ProvisionNotesAsync(proof, token);
        using var tenancy = new TenantContextAccessor();
        tenancy.Initialize(TenantContext.ForTenant(new(ProofDatabase.Alpha)));
        await using var database = new JournalDatabase(
            new DbContextOptionsBuilder<JournalDatabase>().UseNpgsql(proof.Admin).Options,
            tenancy
        );
        await database.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(token);
        database.Entries.AddRange(
            new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Alpha" },
            new JournalEntry { Partition = ProofDatabase.Beta, Text = "Beta" }
        );
        await database.SaveChangesAsync(token);
        await TenantRls.ApplyAsync(database, token);
    }
}
