using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Messaging.DueIntentsPostgres.IntegrationTests;

// Since payload admission, only direct SQL can retain an occurrence that current admission rejects.
public sealed class DueIntentUnreadableTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Due = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);

    // Locked occurrence reads track their rows whatever the context's query tracking default, so
    // release and suppression save under NoTracking defaults too.
    private static readonly QueryTrackingBehavior[] TrackingDefaults =
    [
        QueryTrackingBehavior.TrackAll,
        QueryTrackingBehavior.NoTracking,
        QueryTrackingBehavior.NoTrackingWithIdentityResolution,
    ];

    public static TheoryData<string, QueryTrackingBehavior> Defects()
    {
        var rows = new TheoryData<string, QueryTrackingBehavior>();
        foreach (string defect in new[] { "depth", "name", "oversize" })
        foreach (var tracking in TrackingDefaults)
            rows.Add(defect, tracking);

        return rows;
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task UnreleasableOccurrencesStayPendingWithoutBlockingTheirScope(
        string defect,
        QueryTrackingBehavior tracking
    )
    {
        string connection = await SetupAsync();
        var first = await SeedAsync(connection, 1);
        var released = await SeedAsync(connection, 2);
        var second = await SeedAsync(connection, 3);
        var later = await SeedAsync(connection, 4);
        await CorruptAsync(connection, first.Key, defect);
        await CorruptAsync(connection, second.Key, defect);
        var retained = await RetainedAsync(connection, first.Key);

        await using (var releaser = Open(connection, tracking, Logs))
        {
            await using var transaction = await releaser.Database.BeginTransactionAsync(Token);
            // Unreleasable rows neither fail the call nor count toward the maximum.
            Assert.Equal(
                new[] { released.MessageId, later.MessageId },
                await new PostgresDueIntents<TimerDatabase>(releaser, Outbox).ReleaseAsync(
                    "global",
                    Due.AddHours(1),
                    2,
                    Token
                )
            );
            Assert.Equal(2, await releaser.SaveChangesAsync(Token));

            // Skipped rows stay locked with the released ones until the caller commits.
            await using (var competitor = Open(connection))
            {
                await using var competing = await competitor.Database.BeginTransactionAsync(Token);
                Assert.Empty(
                    await new PostgresDueIntents<TimerDatabase>(competitor, Outbox).ReleaseAsync(
                        "global",
                        Due.AddHours(1),
                        100,
                        Token
                    )
                );
                await competing.RollbackAsync(Token);
            }

            await transaction.CommitAsync(Token);
        }

        Assert.Equal(DueIntentState.Pending, await StateAsync(connection, first.Key));
        Assert.Equal(DueIntentState.Pending, await StateAsync(connection, second.Key));
        Assert.Equal(DueIntentState.Released, await StateAsync(connection, released.Key));
        Assert.Equal(DueIntentState.Released, await StateAsync(connection, later.Key));
        Assert.Equal(retained, await RetainedAsync(connection, first.Key));
        // Each skipped row is logged with its identity, never its payload.
        string reason =
            defect == "oversize"
                ? "has a payload longer than the outbox's budget; it remains pending."
                : "could not be released; it remains pending.";
        foreach (var skipped in new[] { first.Key, second.Key })
            Assert.Contains(Logs.Alerts(), entry =>
                Equals(entry.Values["OccurrenceId"], skipped.OccurrenceId)
                && entry.Message
                    == $"Due occurrence {skipped.ScheduleId}/{skipped.OccurrenceId} {reason}"
            );
        await using (var read = Open(connection))
            Assert.Equal(
                new[] { released.MessageId, later.MessageId }.Order(),
                (
                    await read.Set<OutboxRow>().Select(row => row.MessageId).ToArrayAsync(Token)
                ).Order()
            );

        // With only unreleasable rows left, release fails visibly and names the first.
        await using (var releaser = Open(connection, tracking))
        {
            await using var transaction = await releaser.Database.BeginTransactionAsync(Token);
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new PostgresDueIntents<TimerDatabase>(releaser, Outbox).ReleaseAsync(
                    "global",
                    Due.AddHours(1),
                    100,
                    Token
                )
            );
            Assert.Contains(first.Key.OccurrenceId.ToString(), failure.Message);
            await transaction.RollbackAsync(Token);
        }

        // Suppression cancels by identity without rebuilding the envelope.
        Assert.Equal(
            DueIntentSuppression.Suppressed,
            await SuppressAsync(connection, first.Key, tracking)
        );
        Assert.Equal(
            DueIntentSuppression.Suppressed,
            await SuppressAsync(connection, second.Key, tracking)
        );
        Assert.Equal(
            DueIntentSuppression.AlreadyCancelled,
            await SuppressAsync(connection, first.Key, tracking)
        );
        Assert.Equal(DueIntentState.Cancelled, await StateAsync(connection, first.Key));
        Assert.Equal(DueIntentState.Cancelled, await StateAsync(connection, second.Key));
        Assert.Equal(retained, await RetainedAsync(connection, first.Key));

        await using (var releaser = Open(connection, tracking))
        {
            await using var transaction = await releaser.Database.BeginTransactionAsync(Token);
            Assert.Empty(
                await new PostgresDueIntents<TimerDatabase>(releaser, Outbox).ReleaseAsync(
                    "global",
                    Due.AddHours(1),
                    100,
                    Token
                )
            );
            await transaction.RollbackAsync(Token);
        }
    }

    [Theory]
    [InlineData("depth", DueIntentState.Released, DueIntentSuppression.AlreadyReleased)]
    [InlineData("depth", DueIntentState.Cancelled, DueIntentSuppression.AlreadyCancelled)]
    [InlineData("name", DueIntentState.Released, DueIntentSuppression.AlreadyReleased)]
    public async Task SuppressionReportsTerminalUnreadableOccurrences(
        string defect,
        DueIntentState state,
        DueIntentSuppression expected
    )
    {
        string connection = await SetupAsync();
        var occurrence = await SeedAsync(connection, 1);
        await CorruptAsync(connection, occurrence.Key, defect);
        await SqlAsync(
            connection,
            $"UPDATE timers.due_intents SET state = {(int)state} WHERE occurrence_id = '{occurrence.Key.OccurrenceId}'"
        );

        Assert.Equal(expected, await SuppressAsync(connection, occurrence.Key));
        Assert.Equal(state, await StateAsync(connection, occurrence.Key));
    }

    // Suppression leaves every loaded occurrence tracked, whatever its state or payload, so a
    // later suppression of that key or release of that scope in the same context is refused.
    // Before the payload was mapped as text, a terminal occurrence the provider could not read
    // returned before tracking anything, and both later calls were accepted. Under a NoTracking
    // default the locked read used to leave every occurrence detached: suppression of a Pending
    // occurrence then failed at save, and every later call was accepted.
    public static TheoryData<
        string,
        DueIntentState,
        DueIntentSuppression,
        string,
        QueryTrackingBehavior
    > Suppressions()
    {
        var rows =
            new TheoryData<
                string,
                DueIntentState,
                DueIntentSuppression,
                string,
                QueryTrackingBehavior
            >();
        foreach (string defect in new[] { "none", "depth" })
        foreach (string then in new[] { "release", "suppress" })
        foreach (var tracking in TrackingDefaults)
        {
            rows.Add(
                defect,
                DueIntentState.Pending,
                DueIntentSuppression.Suppressed,
                then,
                tracking
            );
            rows.Add(
                defect,
                DueIntentState.Released,
                DueIntentSuppression.AlreadyReleased,
                then,
                tracking
            );
            rows.Add(
                defect,
                DueIntentState.Cancelled,
                DueIntentSuppression.AlreadyCancelled,
                then,
                tracking
            );
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(Suppressions))]
    public async Task SuppressionKeepsItsOccurrenceTrackedInTheSameContext(
        string defect,
        DueIntentState state,
        DueIntentSuppression expected,
        string then,
        QueryTrackingBehavior tracking
    )
    {
        string connection = await SetupAsync();
        var occurrence = await SeedAsync(connection, 1);
        if (defect != "none")
            await CorruptAsync(connection, occurrence.Key, defect);
        await SqlAsync(
            connection,
            $"UPDATE timers.due_intents SET state = {(int)state} WHERE occurrence_id = '{occurrence.Key.OccurrenceId}'"
        );

        await using var database = Open(connection, tracking);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var intents = new PostgresDueIntents<TimerDatabase>(database, Outbox);
        Assert.Equal(expected, await intents.SuppressAsync(occurrence.Key, Token));
        await database.SaveChangesAsync(Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (then == "release")
                await intents.ReleaseAsync("global", Due.AddHours(1), 1, Token);
            else
                await intents.SuppressAsync(occurrence.Key, Token);
        });
        Assert.Equal(
            then == "release"
                ? "Release each scope in a fresh context without tracked occurrences for that scope."
                : "Use a fresh stored observation once per complete occurrence key.",
            error.Message
        );
        await transaction.RollbackAsync(Token);
    }

    [Fact]
    public async Task UnreadableSuppressionRollsBackWithItsTransaction()
    {
        string connection = await SetupAsync();
        var occurrence = await SeedAsync(connection, 1);
        await CorruptAsync(connection, occurrence.Key, "depth");
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await transaction.CreateSavepointAsync("before_suppression", Token);
            Assert.Equal(
                DueIntentSuppression.Suppressed,
                await new PostgresDueIntents<TimerDatabase>(database, Outbox).SuppressAsync(
                    occurrence.Key,
                    Token
                )
            );
            // Suppression stages the loaded row like any other, even when release cannot
            // rebuild its envelope.
            Assert.Equal(1, await database.SaveChangesAsync(Token));
            await transaction.RollbackToSavepointAsync("before_suppression", Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(DueIntentState.Pending, await StateAsync(connection, occurrence.Key));
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = Open(connection);
        await database.Database.EnsureCreatedAsync(Token);
        await database.CreateOutboxAsync(OutboxTable, Token);
        return connection;
    }

    private static async Task<(DueIntentKey Key, Guid MessageId)> SeedAsync(
        string connection,
        int minutes
    )
    {
        var key = new DueIntentKey("global", Guid.NewGuid(), Guid.NewGuid());
        var message = new OutgoingMessage(
            Guid.NewGuid(),
            "global-route",
            "reminder.ready",
            7,
            JsonSerializer.SerializeToElement(new { minutes })
        );
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        new PostgresDueIntents<TimerDatabase>(database, Outbox).Stage(
            key,
            Due.AddMinutes(minutes),
            message
        );
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return (key, message.MessageId);
    }

    // "oversize" is admissible but longer than the outbox's budget, so only the outbox refuses it.
    private static Task CorruptAsync(string connection, DueIntentKey key, string defect)
    {
        string change = defect switch
        {
            "depth" => $"payload = '{new string('[', 70) + new string(']', 70)}'::jsonb",
            "oversize" => "payload = to_jsonb(repeat('x', 1048576))",
            _ => "message_name = ''",
        };
        return SqlAsync(
            connection,
            $"UPDATE timers.due_intents SET {change} WHERE occurrence_id = '{key.OccurrenceId}'"
        );
    }

    private static async Task<DueIntentSuppression> SuppressAsync(
        string connection,
        DueIntentKey key,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll
    )
    {
        await using var database = Open(connection, tracking);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var result = await new PostgresDueIntents<TimerDatabase>(database, Outbox).SuppressAsync(
            key,
            Token
        );
        await database.SaveChangesAsync(Token);
        // A repeated save reads the stored row back, including a payload the reader rejects.
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);
        return result;
    }

    private static async Task<DueIntentState> StateAsync(string connection, DueIntentKey key)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"SELECT state FROM timers.due_intents WHERE occurrence_id = '{key.OccurrenceId}'",
            database
        );
        return (DueIntentState)(int)(await command.ExecuteScalarAsync(Token))!;
    }

    // Digest of the retained envelope columns, so a skipped or cancelled row stays unchanged.
    private static async Task<string> RetainedAsync(string connection, DueIntentKey key)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT md5(concat_ws('|', due_at, message_id, destination, message_name, schema_version,
                                 payload::text, tenant_key, correlation_id, causation_id))
            FROM timers.due_intents WHERE occurrence_id = '{key.OccurrenceId}'
            """,
            database
        );
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }

    private static async Task SqlAsync(string connection, string sql)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(Token);
    }

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresDueIntents<TimerDatabase>()
        .BuildServiceProvider();

    // The module's outbox, created from the storage DDL beside the EF schema.
    private static readonly StorageTable OutboxTable = new("timers", "outbox");
    private static readonly PostgresOutbox<TimerDatabase> Outbox = new(OutboxTable);

    // Shared by every context that records, so EF builds one more internal service provider.
    private static readonly RecordingLogs Logs = new();

    // Each context gets its own options, and so its own save coordinator.
    private static TimerDatabase Open(
        string connection,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll,
        RecordingLogs? logs = null
    )
    {
        var options = new DbContextOptionsBuilder<TimerDatabase>()
            .UseNpgsql(connection)
            .UseQueryTrackingBehavior(tracking)
            .ConfigureGloamingCapabilities<TimerDatabase>(Capabilities);
        if (logs is not null)
            options.UseLoggerFactory(logs);

        return new(options.Options);
    }

    private sealed class TimerDatabase(DbContextOptions<TimerDatabase> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.MapOutboxRows("timers", "outbox");
            model.ConfigurePostgresDueIntents("timers");
        }
    }
}
