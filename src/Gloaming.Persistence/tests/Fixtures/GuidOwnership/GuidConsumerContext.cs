using Gloaming.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GuidOwnershipConsumer;

// An independently compiled consumer: no identity, tenancy or sample references.
public class GuidConsumerContext(DbContextOptions options, Guid? workspace) : DbContext(options)
{
    public DbSet<AccountReference> Accounts => Set<AccountReference>();
    public DbSet<GlobalLookup> Lookups => Set<GlobalLookup>();
    public int KeyReads { get; private set; }
    private Guid RequiredWorkspace
    {
        get
        {
            KeyReads++;
            return workspace
                ?? throw new InvalidOperationException("Select a workspace explicitly.");
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var account = modelBuilder.Entity<AccountReference>();
        account.ToTable("accounts", "custom_workspace");
        account.HasKey(row => row.Id);
        account.Property(row => row.Id).ValueGeneratedNever();
        account.Property(row => row.Label).IsRequired();
        account.HasQueryFilter("Archived", row => !row.Archived);
        account.HasTenantOwnership(
            row => row.WorkspaceKey,
            () => RequiredWorkspace,
            "IsolationBoundary"
        );
        var lookup = modelBuilder.Entity<GlobalLookup>();
        lookup.ToTable("lookups", "custom_workspace");
        lookup.HasKey(row => row.Id);
        lookup.Property(row => row.Id).ValueGeneratedNever();
    }

    // The save coordinator runs the tenant guard on every save. The guard resolves no scoped
    // service, so one provider serves every context; each context installs its own coordinator.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddTenantOwnershipValidation<GuidConsumerContext, Guid>(context =>
            context.RequiredWorkspace
        )
        .BuildServiceProvider();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.ConfigureGloamingCapabilities<GuidConsumerContext>(Capabilities);
    }
}

public sealed class AccountReference
{
    public Guid Id { get; set; }
    public Guid WorkspaceKey { get; set; }
    public required string Label { get; set; }
    public bool Archived { get; set; }
}

public sealed class GlobalLookup
{
    public Guid Id { get; set; }
    public required string Label { get; set; }
}
