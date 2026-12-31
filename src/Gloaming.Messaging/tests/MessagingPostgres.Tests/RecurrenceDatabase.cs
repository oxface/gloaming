using System.Data.Common;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Postgres.Tests;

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
    }

    public static RecurrenceDatabase Open(string connection, params IInterceptor[] interceptors) =>
        new(
            new DbContextOptionsBuilder<RecurrenceDatabase>()
                .UseNpgsql(connection)
                .AddInterceptors(interceptors)
                .Options
        );
}
