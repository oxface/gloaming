using System.Data.Common;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.Postgres.Tests;

// Executable adopting consumer: a second module context under the notes context's setting, on
// its own table, that joins the notes transaction for one atomic cross-module write.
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
            .WithRls(ProofDatabase.Setting);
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
        await using (
            var database = new JournalDatabase(
                new DbContextOptionsBuilder<JournalDatabase>().UseNpgsql(proof.Admin).Options,
                tenancy
            )
        )
        {
            await database.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(token);
            database.Entries.AddRange(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Alpha" },
                new JournalEntry { Partition = ProofDatabase.Beta, Text = "Beta" }
            );
            await database.SaveChangesAsync(token);
        }

        var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        migration.EnableTenantRowSecurity(
            "journal",
            "partition_key",
            ProofDatabase.Setting,
            "workspace"
        );
        await proof.ApplyAsync(migration, token);
    }
}

internal sealed class JournalEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Partition { get; set; } = "";
    public string Text { get; set; } = "";
}

// No selected entity: UseRls installs the interceptor, but the context performs no tenant setup.
internal sealed class PlainDatabase(DbContextOptions<PlainDatabase> options) : DbContext(options);

// One operation scope holding the owning notes context, as registered by an application, and
// building adopting contexts on its connection with the documented options recipe.
internal sealed class AdoptionOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal ConsumerDatabase Notes { get; }

    internal AdoptionOperation(
        ProofDatabase proof,
        string partition,
        RlsScope scope = RlsScope.Transaction
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRowSecurity<ConsumerDatabase>();
        services.AddTenantOwnershipValidation<ConsumerDatabase, string>(context =>
            context.RequiredPartition
        );
        services.AddPostgresTenantRowSecurity<JournalDatabase>();
        services.AddTenantOwnershipValidation<JournalDatabase, string>(context =>
            context.RequiredPartition
        );
        services.AddPostgresTenantRowSecurity<LedgerDatabase>();
        services.AddPostgresTenantRowSecurity<PlainDatabase>();
        services.AddDbContext<ConsumerDatabase>(
            (provider, options) =>
                options.UseNpgsql(proof.Runtime).UseRls<ConsumerDatabase>(provider, scope)
        );
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(TenantContext.ForTenant(new(partition)));
        Notes = _scope.ServiceProvider.GetRequiredService<ConsumerDatabase>();
    }

    // The adopting-context recipe: native options on the shared connection, then UseRls with the
    // operation's provider. Options built without UseRls would skip setup and the command guard.
    internal TContext Adopting<TContext>(
        DbConnection connection,
        RlsAdoption adoption = RlsAdoption.SameSettingAndTenant
    )
        where TContext : DbContext
    {
        var options = new DbContextOptionsBuilder<TContext>().UseNpgsql(connection);
        options.UseRls<TContext>(_scope.ServiceProvider, adoption: adoption);
        return ActivatorUtilities.CreateInstance<TContext>(_scope.ServiceProvider, options.Options);
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
