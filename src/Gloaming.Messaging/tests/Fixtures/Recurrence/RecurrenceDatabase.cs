using System.Globalization;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.RecurrenceProof;

public sealed class RecurrenceDatabase(DbContextOptions<RecurrenceDatabase> options)
    : DbContext(options)
{
    // The module's outbox table, created from the storage package's DDL beside the EF schema.
    public static StorageTable OutboxTable { get; } = new("recurrence", "outbox");

    // The outbox that released occurrences enqueue into on the context's transaction.
    public static PostgresOutbox<RecurrenceDatabase> Outbox { get; } = new(OutboxTable);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.MapOutboxRows(OutboxTable.Schema, OutboxTable.Name);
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
