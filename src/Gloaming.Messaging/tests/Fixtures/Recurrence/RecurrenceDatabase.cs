using System.Globalization;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.RecurrenceProof;

public sealed class RecurrenceDatabase(DbContextOptions<RecurrenceDatabase> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigurePostgresOutbox("recurrence", "outbox");
        modelBuilder.ConfigurePostgresDueIntents("recurrence");
        modelBuilder.ConfigurePostgresRecurrence("recurrence");
        modelBuilder
            .Entity<MaintenanceProbe>()
            .ToTable("maintenance_probe", "recurrence")
            .HasKey(row => row.Id);
    }

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresRecurrence<RecurrenceDatabase>()
        .BuildServiceProvider();

    // Each context gets its own options, and so its own save coordinator.
    public static RecurrenceDatabase Open(string connection, params IInterceptor[] interceptors) =>
        Open(connection, QueryTrackingBehavior.TrackAll, interceptors);

    public static RecurrenceDatabase Open(
        string connection,
        QueryTrackingBehavior tracking,
        params IInterceptor[] interceptors
    ) =>
        new(
            new DbContextOptionsBuilder<RecurrenceDatabase>()
                .UseNpgsql(connection)
                .UseQueryTrackingBehavior(tracking)
                .AddInterceptors(interceptors)
                .ConfigureGloamingCapabilities<RecurrenceDatabase>(Capabilities)
                .Options
        );
}

public sealed class MaintenanceProbe
{
    public int Id { get; set; }
    public string RequiredValue { get; set; } = null!;
}
