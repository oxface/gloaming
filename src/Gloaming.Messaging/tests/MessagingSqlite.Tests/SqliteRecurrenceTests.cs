using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// The recurrence behaviour suite on SQLite through plain Microsoft.Data.Sqlite. Caller transactions
// begin deferred, the hardest case: planning and stopping must take the write lock themselves.
public sealed class SqliteRecurrenceTests : RecurrenceBehaviour<SqliteRecurrenceTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    // The envelope factory runs after planning read the generation and before it wrote anything.
    // Without the lock the competing write would commit there and planning would fail to upgrade
    // its read.
    [Fact]
    public async Task Planning_InADeferredTransaction_BlocksAnotherWriterBeforeItWrites()
    {
        await using var harness = await HarnessAsync();
        var key = new RecurringIntentKey("billing", Guid.NewGuid(), Guid.NewGuid());
        var anchor = new DateTimeOffset(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);
        var calendar = new IntervalRecurrenceCalendar("hourly-v1", anchor, TimeSpan.FromHours(1));
        var token = TestContext.Current.CancellationToken;
        await harness.CommitAsync(transaction =>
            harness.Recurrence.RegisterAsync(
                transaction,
                key,
                calendar,
                MissedOccurrences.Skip,
                token
            )
        );
        var competitor = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        competitor.DefaultTimeout = 1;
        SqliteException? busy = null;

        var plan = await harness.CommitAsync(transaction =>
            harness.Recurrence.PlanAsync(
                transaction,
                key,
                calendar,
                MissedOccurrences.Skip,
                anchor,
                1,
                occurrence =>
                {
                    using var write = competitor.CreateCommand();
                    write.CommandText = "INSERT INTO \"invoices\" (id) VALUES ('competitor')";
                    busy = Assert.Throws<SqliteException>(() => write.ExecuteNonQuery());
                    return new(
                        occurrence.MessageId,
                        "billing.route",
                        "billing.hourly",
                        1,
                        JsonElement.Parse("{}")
                    );
                },
                token
            )
        );

        Assert.Equal(new(1, 0, false), plan);
        Assert.Equal(5, busy?.SqliteErrorCode);
    }

    [Fact]
    public void Registration_RepeatedForOneStore_IsRejected()
    {
        var services = new ServiceCollection()
            .AddScoped<IDueIntents<Billing>, TestDueIntents<Billing>>()
            .AddSqliteRecurrence<Billing>(new("main", "recurring_intents"));
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SqliteRecurringIntents<Billing>>());

        Assert.Throws<InvalidOperationException>(() =>
            services.AddSqliteRecurrence<Billing>(new("main", "other"))
        );
    }

    protected override async Task<RecurrenceHarness<Billing>> HarnessAsync()
    {
        var harness = new SqliteRecurrenceHarness<Billing>(
            await SqliteCaller.CreateAsync<Billing>(deferred: true)
        );
        await harness.ExecuteAsync(SqliteRecurrenceHarness<Billing>.Ddl);
        return harness;
    }
}
