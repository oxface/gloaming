using System.Transactions;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.RecurrenceProof;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

// What recurrence asks of its table name, its registration and the caller's transaction.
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

    [Fact]
    public void Registration_RepeatedForOneStore_IsRejected()
    {
        var services = new ServiceCollection()
            .AddScoped<IDueIntents<RecurrenceDatabase>>(_ => RecurrenceDatabase.DueIntents)
            .AddPostgresRecurrence<RecurrenceDatabase>(RecurrenceDatabase.GenerationTable);
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        using var scope = provider.CreateScope();
        Assert.NotNull(
            scope.ServiceProvider.GetRequiredService<PostgresRecurringIntents<RecurrenceDatabase>>()
        );

        Assert.Throws<InvalidOperationException>(() =>
            services.AddPostgresRecurrence<RecurrenceDatabase>(new("other", "recurring_intents"))
        );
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

    [Fact]
    public async Task RecurrenceOperations_BesideAnAmbientTransaction_AreRejected()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var database = RecurrenceDatabase.Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var recurrence = RecurrenceDatabase.Recurrence;
        foreach (
            var call in new Func<Task>[]
            {
                () =>
                    recurrence.RegisterAsync(
                        database.Transaction,
                        Key,
                        definition.Calendar,
                        definition.Missed,
                        Token
                    ),
                () =>
                    recurrence.PlanAsync(
                        database.Transaction,
                        Key,
                        definition.Calendar,
                        definition.Missed,
                        Anchor,
                        1,
                        Maintenance,
                        Token
                    ),
                () => recurrence.StopAsync(database.Transaction, Key, 1, Token),
            }
        )
            await Assert.ThrowsAsync<InvalidOperationException>(call);
    }
}
