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

namespace Gloaming.Messaging.ContributionsPostgres.IntegrationTests;

// Only direct SQL can retain a set definition or contribution that current rules reject.
public sealed class ContributionReadbackTests(PostgreSqlFixture postgres)
{
    private const string InvalidDefinition =
        "Unsupported or invalid retained contribution-set definition.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Due = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ContributionSetKey Key = new(
        "readback",
        Guid.Parse("00000000-0000-0000-0000-000000000081"),
        Guid.Parse("00000000-0000-0000-0000-000000000082")
    );

    // Each defect passes the retained envelope protocol and reader; only OutgoingMessage admission
    // refuses it.
    [Theory]
    [InlineData("budget")]
    [InlineData("name")]
    public Task CompletionRebuildsItsRetainedEnvelopeThroughAdmission(string defect) =>
        defect == "name"
            ? CompletionRefusesAsync<ArgumentException>("{Message,MessageName}", "\"\"")
            : CompletionRefusesAsync<JsonException>(
                "{Message,Payload}",
                $"[{string.Join(",", Enumerable.Repeat("1e131000", 9))}]"
            );

    // The retained reader's depth bound refuses this payload before admission runs.
    [Fact]
    public Task CompletionRefusesARetainedPayloadBeyondTheReaderDepthBound() =>
        CompletionRefusesAsync<JsonException>(
            "{Message,Payload}",
            new string('[', 70) + new string(']', 70)
        );

    // Every way the retained definition can fail to rebuild surfaces as InvalidDataException from
    // both operations, before anything is staged. The library cannot close such a generation, but
    // its timeout signal can still be suppressed by key while the set row stays unchanged.
    [Theory]
    [InlineData("expected-type")]
    [InlineData("expected-protocol")]
    [InlineData("expected-identities")]
    [InlineData("template-protocol")]
    [InlineData("template-admission")]
    public async Task UnreadableDefinitionRefusesBothOperationsAndKeepsTheGenerationRetained(
        string defect
    )
    {
        (string sql, string message, Type? inner) = defect switch
        {
            "expected-type" => (
                "expected = jsonb_set(expected, '{Protocol}', '\"one\"')",
                InvalidDefinition,
                typeof(JsonException)
            ),
            "expected-protocol" => (
                "expected = jsonb_set(expected, '{Protocol}', '2')",
                InvalidDefinition,
                null
            ),
            "expected-identities" => (
                "expected = jsonb_set(expected, '{Identities}', '[\"a\", \"a\"]')",
                InvalidDefinition,
                typeof(ArgumentException)
            ),
            "template-protocol" => (
                "timeout_outcome = jsonb_set(timeout_outcome, '{Protocol}', '2')",
                "Unsupported retained contribution outcome envelope.",
                null
            ),
            "template-admission" => (
                "timeout_signal = jsonb_set(timeout_signal, '{Message,MessageName}', '\"\"')",
                InvalidDefinition,
                typeof(ArgumentException)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        string connection = await SetupAsync();
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a"));
        await SqlAsync(connection, $"UPDATE readback.contribution_sets SET {sql}");
        string retained = await RetainedAsync(connection);

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var sets = new PostgresContributionSets<ReadbackDatabase>(database, Outbox);
            Refused(
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    sets.AddAsync(Key, "b", Value("b"), Token)
                ),
                message,
                inner
            );
            Assert.All(database.ChangeTracker.Entries(), entry =>
                Assert.Equal(EntityState.Unchanged, entry.State)
            );
            await transaction.RollbackAsync(Token);
        }

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Refused(
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    new PostgresContributionSets<ReadbackDatabase>(database, Outbox).TimeoutAsync(
                        Key,
                        Due,
                        Token
                    )
                ),
                message,
                inner
            );
            Assert.All(database.ChangeTracker.Entries(), entry =>
                Assert.Equal(EntityState.Unchanged, entry.State)
            );
            await transaction.RollbackAsync(Token);
        }

        await AssertUnchangedAsync(connection, retained, DueIntentState.Pending);

        // The timer's finite key is the set key; suppressing it reads no set definition.
        Assert.Equal(
            DueIntentSuppression.Suppressed,
            await WriteAsync(connection, database =>
                new PostgresDueIntents<ReadbackDatabase>(database, Outbox).SuppressAsync(
                    new(Key.ScopeKey, Key.WorkId, Key.GenerationId),
                    Token
                )
            )
        );
        await AssertUnchangedAsync(connection, retained, DueIntentState.Cancelled);
    }

    // A retained contribution outside the value rules refuses every later contribution, but
    // timeout reads no contributions, so the generation can still close when due. The provider
    // decodes a payload beyond the reader depth before any value rule runs.
    [Theory]
    [InlineData("name")]
    [InlineData("null")]
    [InlineData("depth")]
    public async Task UnreadableContributionRefusesAddButTimeoutStillClosesTheGeneration(
        string defect
    )
    {
        string assignment = defect switch
        {
            "name" => "name = ' '",
            "null" => "payload = 'null'",
            "depth" => $"payload = '{new string('[', 70) + new string(']', 70)}'",
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        string connection = await SetupAsync();
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a"));
        await SqlAsync(connection, $"UPDATE readback.contributions SET {assignment}");
        string retained = await RetainedAsync(connection);

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new PostgresContributionSets<ReadbackDatabase>(database, Outbox).AddAsync(
                    Key,
                    "b",
                    Value("b"),
                    Token
                )
            );
            Assert.Equal("Invalid retained contribution content.", refused.Message);
            if (defect == "depth")
                Assert.True(
                    refused.InnerException is JsonException
                        || refused.InnerException?.InnerException is JsonException
                );
            else
                Assert.IsType<ArgumentException>(refused.InnerException);

            Assert.All(database.ChangeTracker.Entries(), entry =>
                Assert.Equal(EntityState.Unchanged, entry.State)
            );
            await transaction.RollbackAsync(Token);
        }

        await AssertUnchangedAsync(connection, retained, DueIntentState.Pending);
        Assert.Equal(
            ContributionTimeoutResult.TimedOut,
            await WriteAsync(connection, database =>
                new PostgresContributionSets<ReadbackDatabase>(database, Outbox).TimeoutAsync(
                    Key,
                    Due,
                    Token
                )
            )
        );

        await using var read = Open(connection);
        Assert.Equal(
            ContributionSetState.TimedOut,
            (await read.Set<ContributionSetRecord>().SingleAsync(Token)).State
        );
        Assert.Equal(
            "consumer.timed-out",
            (await read.Set<OutboxRow>().SingleAsync(Token)).MessageName
        );
        Assert.Equal(
            DueIntentState.Cancelled,
            (await read.Set<DueIntentRecord>().SingleAsync(Token)).State
        );
    }

    // Completes the set after direct SQL replaces one retained completion value, then asserts
    // that the completing call fails without staging anything or changing what is retained.
    private async Task CompletionRefusesAsync<TInner>(string path, string value)
        where TInner : Exception
    {
        string connection = await SetupAsync();
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a"));
        await SqlAsync(
            connection,
            $"UPDATE readback.contribution_sets SET completion = jsonb_set(completion, '{path}', '{value}'::jsonb)"
        );
        string retained = await RetainedAsync(connection);

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new PostgresContributionSets<ReadbackDatabase>(database, Outbox).AddAsync(
                    Key,
                    "b",
                    Value("b"),
                    Token
                )
            );
            Assert.Equal(InvalidDefinition, refused.Message);
            Assert.IsAssignableFrom<TInner>(refused.InnerException);

            // The outbox inserts on the caller's transaction at once, so a staged notice would
            // already be visible to this transaction.
            Assert.Equal(0, await database.Set<OutboxRow>().CountAsync(Token));
            Assert.Empty(database.ChangeTracker.Entries<ContributionRecord>());
            await transaction.RollbackAsync(Token);
        }

        await AssertUnchangedAsync(connection, retained, DueIntentState.Pending);
    }

    private static void Refused(InvalidDataException refused, string message, Type? inner)
    {
        Assert.Equal(message, refused.Message);
        if (inner is null)
            Assert.Null(refused.InnerException);
        else
            Assert.IsAssignableFrom(inner, refused.InnerException);
    }

    private static async Task AssertUnchangedAsync(
        string connection,
        string retained,
        DueIntentState timer
    )
    {
        await using var read = Open(connection);
        var head = await read.Set<ContributionSetRecord>().AsNoTracking().SingleAsync(Token);
        Assert.Equal(ContributionSetState.Open, head.State);
        Assert.Equal(2, head.Revision);
        // Projected, so a payload the provider cannot decode stays unread.
        Assert.Equal(
            "a",
            await read.Set<ContributionRecord>()
                .Select(content => content.ContributorId)
                .SingleAsync(Token)
        );
        Assert.Empty(await read.Set<OutboxRow>().ToArrayAsync(Token));
        Assert.Equal(timer, (await read.Set<DueIntentRecord>().SingleAsync(Token)).State);
        Assert.Equal(retained, await RetainedAsync(connection));
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(OutboxTable, Token);
        }

        await WriteAsync(connection, database =>
        {
            new PostgresContributionSets<ReadbackDatabase>(database, Outbox).Register(
                Key,
                new(
                    ["a", "b"],
                    2,
                    Message("consumer.completed"),
                    new(Due, Message("consumer.timer"), Message("consumer.timed-out"))
                )
            );
            return Task.FromResult(true);
        });
        return connection;
    }

    private static OutgoingMessage Message(string name) =>
        new(
            Guid.NewGuid(),
            "selected-route",
            name,
            1,
            JsonSerializer.SerializeToElement(new { body = "retained" })
        );

    private static Task<ContributionResult> AddAsync(string connection, string contributor) =>
        WriteAsync(connection, database =>
            new PostgresContributionSets<ReadbackDatabase>(database, Outbox).AddAsync(
                Key,
                contributor,
                Value(contributor),
                Token
            )
        );

    private static ContributionValue Value(string contributor) =>
        new("consumer.content", 1, JsonSerializer.SerializeToElement(new { contributor }));

    private static async Task<T> WriteAsync<T>(
        string connection,
        Func<ReadbackDatabase, Task<T>> operation
    )
    {
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        T result = await operation(database);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    // Digest of the whole retained set row, so a refused operation leaves every column unchanged.
    private static async Task<string> RetainedAsync(string connection)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT md5(row_to_json(sets)::text) FROM readback.contribution_sets sets",
            database
        );
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }

    private static async Task SqlAsync(string connection, string sql)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, database);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
    }

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresContributions<ReadbackDatabase>()
        .BuildServiceProvider();

    // The module's outbox, created from the storage DDL beside the EF schema.
    private static readonly StorageTable OutboxTable = new("readback", "outbox");
    private static readonly PostgresOutbox<ReadbackDatabase> Outbox = new(OutboxTable);

    // Each context gets its own options, and so its own save coordinator.
    private static ReadbackDatabase Open(string connection) =>
        new(
            new DbContextOptionsBuilder<ReadbackDatabase>()
                .UseNpgsql(connection)
                .ConfigureGloamingCapabilities<ReadbackDatabase>(Capabilities)
                .Options
        );

    private sealed class ReadbackDatabase(DbContextOptions<ReadbackDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.MapOutboxRows("readback", "outbox");
            model.ConfigurePostgresDueIntents("readback");
            model.ConfigurePostgresContributions("readback");
        }
    }
}
