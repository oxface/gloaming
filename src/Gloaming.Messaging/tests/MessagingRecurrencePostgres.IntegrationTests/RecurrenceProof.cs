using System.Text.Json;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.RecurrenceProof;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

// One database per test with one registered generation, and the steps the recurrence suites share.
public abstract class RecurrenceProof(PostgreSqlFixture postgres)
{
    protected static readonly DateTimeOffset Anchor = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    protected static readonly RecurringIntentKey Key = new(
        "maintenance",
        Guid.Parse("00000000-0000-0000-0000-000000000051"),
        Guid.Parse("00000000-0000-0000-0000-000000000052")
    );

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected async Task<string> SetupAsync(PlannedSchedule definition)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = RecurrenceDatabase.Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(RecurrenceDatabase.OutboxTable, Token);
            await database.CreateDueIntentsAsync(RecurrenceDatabase.DueIntentTable, Token);
            await database.Database.ExecuteSqlRawAsync(
                PostgresMessagingSchema.CreateRecurringIntentTableSql(
                    RecurrenceDatabase.GenerationTable
                ),
                Token
            );
        }

        await RegisterAsync(connection, Key, definition);
        return connection;
    }

    protected static Task RegisterAsync(
        string connection,
        RecurringIntentKey key,
        PlannedSchedule definition
    ) => WriteAsync(connection, async database =>
        {
            await RecurrenceDatabase.Recurrence.RegisterAsync(
                database.Transaction,
                key,
                definition.Calendar,
                definition.Missed,
                Token
            );
            return true;
        });

    protected static PlannedSchedule Interval(MissedOccurrences missed) =>
        new PlannedSchedule(
            new IntervalRecurrenceCalendar("rotation-v1", Anchor, TimeSpan.FromMinutes(5)),
            missed
        );

    protected static OutgoingMessage Maintenance(RecurringOccurrence occurrence) =>
        new(
            occurrence.MessageId,
            "storage-worker",
            "maintenance.rotate",
            1,
            JsonSerializer.SerializeToElement(
                new { partition = "storage", nominal = occurrence.DueAt }
            )
        );

    protected static Task<RecurrencePlan> PlanAsync(
        string connection,
        PlannedSchedule definition,
        DateTimeOffset observed,
        int budget = 100,
        Func<RecurringOccurrence, OutgoingMessage>? envelope = null
    ) =>
        WriteAsync(connection, database =>
            RecurrenceDatabase.Recurrence.PlanAsync(
                database.Transaction,
                Key,
                definition.Calendar,
                definition.Missed,
                observed,
                budget,
                envelope ?? Maintenance,
                Token
            )
        );

    protected static Task<RecurrenceStop> StopAsync(string connection, int maximum) =>
        WriteAsync(connection, database =>
            RecurrenceDatabase.Recurrence.StopAsync(database.Transaction, Key, maximum, Token)
        );

    // Commits without any SaveChanges: the operation has already written its rows.
    protected static async Task<T> WriteAsync<T>(
        string connection,
        Func<RecurrenceDatabase, Task<T>> operation
    )
    {
        await using var database = RecurrenceDatabase.Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var result = await operation(database);
        await transaction.CommitAsync(Token);
        return result;
    }

    protected static async Task ExpectedAsync(string connection, params DateTimeOffset[] expected)
    {
        await using var read = RecurrenceDatabase.Open(connection);
        var rows = await read.Set<DueIntentRow>().OrderBy(row => row.DueAt).ToArrayAsync(Token);
        Assert.Equal(expected, rows.Select(row => row.DueAt));
        Assert.Equal(rows.Length, rows.Select(row => row.MessageId).Distinct().Count());
    }

    protected static async Task<string> ProgressAsync(string connection)
    {
        await using var read = RecurrenceDatabase.Open(connection);
        return (await read.Set<RecurringIntentRow>().SingleAsync(Token)).Progress;
    }

    // Replaces retained columns of the single generation directly, as another writer could.
    protected static async Task UpdateAsync(string connection, string assignment)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"UPDATE recurrence.recurring_intents SET {assignment}",
            database
        );
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
    }

    protected static async Task WaitForLockAsync(string connection)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
            observer
        );
        while ((long)(await command.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(25, deadline.Token);
    }
}
