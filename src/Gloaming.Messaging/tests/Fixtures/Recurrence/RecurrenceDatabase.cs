using System.Data.Common;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.RecurrenceProof;

public sealed class RecurrenceDatabase(DbContextOptions<RecurrenceDatabase> options)
    : DbContext(options)
{
    // The module's Messaging tables, created from the packages' DDL beside the EF schema.
    public static StorageTable OutboxTable { get; } = new("recurrence", "outbox");
    public static StorageTable DueIntentTable { get; } = new("recurrence", "due_intents");
    public static StorageTable GenerationTable { get; } = new("recurrence", "recurring_intents");

    public static PostgresDueIntents<RecurrenceDatabase> DueIntents { get; } =
        new(DueIntentTable, OutboxTable);
    public static PostgresRecurringIntents<RecurrenceDatabase> Recurrence { get; } =
        new(GenerationTable, DueIntents);

    // The context's current transaction, as an EF caller passes it to the operations.
    public DbTransaction Transaction => Database.CurrentTransaction!.GetDbTransaction();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.MapOutboxRows(OutboxTable.Schema, OutboxTable.Name);
        modelBuilder.MapDueIntentRows(DueIntentTable.Schema, DueIntentTable.Name);
        var row = modelBuilder.Entity<RecurringIntentRow>();
        row.ToTable(GenerationTable.Name, GenerationTable.Schema, mapping =>
            mapping.ExcludeFromMigrations()
        );
        row.HasKey(value => new
        {
            value.ScopeKey,
            value.ScheduleId,
            value.GenerationId,
        });
        row.Property(value => value.ScopeKey).HasColumnName("scope_key");
        row.Property(value => value.ScheduleId).HasColumnName("schedule_id");
        row.Property(value => value.GenerationId).HasColumnName("generation_id");
        row.Property(value => value.Definition).HasColumnName("definition");
        row.Property(value => value.Progress).HasColumnName("progress");
        row.Property(value => value.State).HasColumnName("state");
        modelBuilder
            .Entity<MaintenanceProbe>()
            .ToTable("maintenance_probe", "recurrence")
            .HasKey(value => value.Id);
    }

    public static RecurrenceDatabase Open(string connection, params IInterceptor[] interceptors) =>
        new(
            new DbContextOptionsBuilder<RecurrenceDatabase>()
                .UseNpgsql(connection)
                .AddInterceptors(interceptors)
                .Options
        );
}

public sealed class MaintenanceProbe
{
    public int Id { get; set; }
    public string RequiredValue { get; set; } = null!;
}
