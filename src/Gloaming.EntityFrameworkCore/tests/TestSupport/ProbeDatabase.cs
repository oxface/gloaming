using Gloaming.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.TestSupport;

// A consumer row with one value the database generates at insert.
public sealed class ProbeRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
    public int Generated { get; set; }
}

// A context whose model requires the probe capability, so the save coordinator runs it.
public sealed class ProbeDatabase(DbContextOptions<ProbeDatabase> options) : DbContext(options)
{
    public const string Capability = "probe";

    public static ProbeDatabase Open(
        TestDatabase provider,
        string connection,
        IServiceProvider capabilities
    ) =>
        new(
            provider
                .Use(new DbContextOptionsBuilder<ProbeDatabase>(), connection)
                .ConfigureGloamingCapabilities<ProbeDatabase>(capabilities)
                .Options
        );

    // A context without the save coordinator, for the transaction and stored-read proofs.
    public static ProbeDatabase Plain(TestDatabase provider, string connection) =>
        new(provider.Use(new DbContextOptionsBuilder<ProbeDatabase>(), connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.RequireGloamingCapability(Capability, "AddProbe");
        modelBuilder.Entity<ProbeRow>(row =>
        {
            row.ToTable("probe_rows");
            row.HasKey(item => item.Id);
            row.Property(item => item.Id).ValueGeneratedNever();
            row.Property(item => item.Generated).HasDefaultValueSql("42");
        });
    }

    public static async Task<string> CreateAsync(
        TestDatabase provider,
        CancellationToken cancellationToken
    )
    {
        string connection = await provider.CreateDatabaseAsync(cancellationToken);
        await using var database = Plain(provider, connection);
        await database.Database.EnsureCreatedAsync(cancellationToken);
        return connection;
    }

    public static async Task<string[]> NamesAsync(
        TestDatabase provider,
        string connection,
        CancellationToken cancellationToken
    )
    {
        await using var read = Plain(provider, connection);
        return await read.Set<ProbeRow>()
            .OrderBy(row => row.Name)
            .Select(row => row.Name)
            .ToArrayAsync(cancellationToken);
    }
}

// Counts the coordinator's calls and can refuse a save, as a capability's guard would.
public sealed class ProbeGuard
{
    public int Calls { get; set; }

    public string[] Tracked { get; set; } = [];

    public bool Refuse { get; set; }

    public static ServiceProvider Register(ProbeGuard guard) =>
        new ServiceCollection()
            .TryAddGloamingCapability<ProbeDatabase>(
                ProbeDatabase.Capability,
                CapabilityPhase.Validate,
                (_, database) =>
                {
                    guard.Calls++;
                    guard.Tracked =
                    [
                        .. database
                            .ChangeTracker.Entries<ProbeRow>()
                            .Where(entry => entry.State == EntityState.Added)
                            .Select(entry => entry.Entity.Name),
                    ];
                    if (guard.Refuse)
                        throw new InvalidOperationException("The probe guard refused the save.");
                }
            )
            .BuildServiceProvider();
}
