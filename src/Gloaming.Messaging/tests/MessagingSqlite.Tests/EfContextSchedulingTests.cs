using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Sqlite.Tests;

// A module on EF Core that plans its recurring work in transactions of its context. What a save
// beside it decides is in EfSchedulingBehaviour.
public sealed class EfContextSchedulingTests : IAsyncLifetime
{
    private const string Scope = "billing";
    private static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);

    // Planning at Due passes over the occurrence at that instant and stages the next one.
    private static readonly DateTimeOffset Next = Due.AddHours(1);
    private static readonly RecurringIntentKey Generation = new(
        Scope,
        Guid.NewGuid(),
        Guid.NewGuid()
    );
    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Due,
        TimeSpan.FromHours(1)
    );
    private static readonly SqliteDueIntents<InvoiceContext> Intents = new(
        SqliteScheduling.DueIntents,
        SqliteBilling.Outbox
    );
    private static readonly SqliteRecurringIntents<InvoiceContext> Recurrence = new(
        SqliteScheduling.Generations,
        Intents
    );

    private readonly string _connection = SqliteBilling.NewDatabase();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var setup = new SqliteConnection(_connection);
        await setup.OpenAsync(Token);
        await using var command = setup.CreateCommand();
        command.CommandText = SqliteBilling.Ddl + SqliteScheduling.Ddl;
        await command.ExecuteNonQueryAsync(Token);
    }

    public ValueTask DisposeAsync()
    {
        SqliteBilling.DeleteDatabase(_connection);
        return ValueTask.CompletedTask;
    }

    // Each step runs in its own context and transaction, so it sees only what the one before
    // committed.
    [Fact]
    public async Task Recurrence_PlannedAgainAndStoppedThroughAContext_ContinuesFromWhatWasCommitted()
    {
        await WriteAsync(
            async (_, transaction) =>
            {
                await RegisterAsync(transaction);
                return true;
            }
        );

        Assert.Equal(new(1, 0, false), await WriteAsync((_, tx) => PlanAsync(tx)));
        Assert.Equal(new(0, 0, false), await WriteAsync((_, tx) => PlanAsync(tx)));
        Assert.Equal(
            new(1, false),
            await WriteAsync((_, tx) => Recurrence.StopAsync(tx, Generation, 100, Token))
        );
        Assert.Empty(
            await WriteAsync((_, tx) => Intents.ReleaseAsync(tx, Scope, Next, 100, Token))
        );
        Assert.Equal(1, await CountAsync("\"due\"\"intents\""));
    }

    private static Task RegisterAsync(DbTransaction transaction) =>
        Recurrence.RegisterAsync(transaction, Generation, Hourly, MissedOccurrences.Skip, Token);

    private static Task<RecurrencePlan> PlanAsync(DbTransaction transaction) =>
        Recurrence.PlanAsync(
            transaction,
            Generation,
            Hourly,
            MissedOccurrences.Skip,
            Due,
            100,
            new EnvelopeFactory(occurrence => Message(occurrence.MessageId)),
            Token
        );

    private static OutgoingMessage Message(Guid id) =>
        new(id, "billing.route", "billing.reminder", 1, JsonElement.Parse("{}"));

    private async Task<T> WriteAsync<T>(Func<InvoiceContext, DbTransaction, Task<T>> operation)
    {
        await using var database = new InvoiceContext(_connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var result = await operation(database, transaction.GetDbTransaction());
        await transaction.CommitAsync(Token);
        return result;
    }

    // Only this file's fixed table names are concatenated.
    private async Task<long> CountAsync(string table)
    {
        await using var reads = new SqliteConnection(_connection);
        await reads.OpenAsync(Token);
        await using var command = reads.CreateCommand();
        command.CommandText = "SELECT count(*) FROM " + table;
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }

    private sealed class InvoiceContext(string connection) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite(connection);
    }
}
