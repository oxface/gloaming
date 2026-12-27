using System.Data;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Postgres.Tests;

// What recurrence asks of its table name and the caller's transaction.
public sealed class RecurrenceSetupTests(PostgreSqlFixture postgres) : RecurrenceProof(postgres)
{
    [Fact]
    public void TableName_LongerThanPostgresKeeps_IsRejectedBeforeConnecting()
    {
        // 32 characters, 64 bytes in UTF-8.
        var truncated = new StorageTable("maintenance", new string('é', 32));
        var services = new ServiceCollection();
        foreach (
            var call in new Action[]
            {
                () => PostgresMessagingSchema.CreateRecurringIntentTableSql(truncated),
                () => services.AddPostgresRecurrence<RecurrenceDatabase>(truncated),
                () =>
                    _ = new PostgresRecurringIntents<RecurrenceDatabase>(
                        truncated,
                        RecurrenceDatabase.DueIntents
                    ),
            }
        )
            Assert.Equal("table", Assert.Throws<ArgumentException>(call).ParamName);

        Assert.Empty(services);
    }

    // Registration only inserts. Planning and stopping decide on what a transaction they waited for
    // committed, which needs ReadCommitted.
    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task RecurrenceOperations_UnderAStricterIsolationLevel_AreRejectedOnlyIfTheyLock(
        IsolationLevel isolation
    )
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var database = RecurrenceDatabase.Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(
            isolation,
            Token
        );
        var recurrence = RecurrenceDatabase.Recurrence;
        var key = new RecurringIntentKey(Key.ScopeKey, Key.ScheduleId, Guid.NewGuid());

        await recurrence.RegisterAsync(
            database.Transaction,
            key,
            definition.Calendar,
            definition.Missed,
            Token
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            recurrence.PlanAsync(
                database.Transaction,
                key,
                definition.Calendar,
                definition.Missed,
                Anchor,
                1,
                Maintenance,
                Token
            )
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            recurrence.StopAsync(database.Transaction, key, 1, Token)
        );
        await transaction.CommitAsync(Token);
    }
}
