using System.Globalization;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.RecurrenceProof;

public static class Application
{
    public static async Task Main(string[] args)
    {
        string connection = Environment.GetEnvironmentVariable("RECURRENCE_CONNECTION")
            ?? throw new InvalidOperationException("Select a disposable recurrence database.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var key = new RecurringIntentKey(
            "maintenance",
            Guid.Parse("00000000-0000-0000-0000-000000000051"),
            Guid.Parse("00000000-0000-0000-0000-000000000052")
        );
        var anchor = new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        var definition = RecurrenceDefinition.Every(
            "rotation-v1",
            anchor,
            TimeSpan.FromMinutes(5),
            MissedOccurrences.Skip
        );
        await using var database = RecurrenceDatabase.Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        var result = await new PostgresRecurringIntents<RecurrenceDatabase>(database).PlanAsync(
            key,
            definition,
            DateTimeOffset.Parse(args[0], CultureInfo.InvariantCulture),
            10,
            occurrence =>
                new(
                    occurrence.MessageId,
                    "storage-worker",
                    "maintenance.rotate",
                    1,
                    JsonSerializer.SerializeToElement(
                        new { partition = "storage", nominal = occurrence.DueAt }
                    )
                ),
            token
        );
        Console.WriteLine("STAGED:" + result.Staged);
        await PauseAsync("staged", token);
        await database.SaveChangesAsync(token);
        Console.WriteLine("SAVED");
        await PauseAsync("saved", token);
        await transaction.CommitAsync(token);
        Console.WriteLine("COMMITTED");
        await PauseAsync("committed", token);
    }

    private static async Task PauseAsync(string phase, CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("RECURRENCE_PAUSE") != phase)
            return;

        Console.WriteLine("PAUSED:" + phase);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
}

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
