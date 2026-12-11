using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Messaging.Tests;

// Since payload admission, only direct SQL can retain a completion that current admission rejects.
[Collection("Messaging PostgreSQL")]
public sealed class ContributionReadbackTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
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

    // Completes the set after direct SQL replaces one retained completion value, then asserts
    // that the completing call fails without staging anything or changing what is retained.
    private async Task CompletionRefusesAsync<TException>(string path, string value)
        where TException : Exception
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
            await Assert.ThrowsAnyAsync<TException>(() =>
                new PostgresContributionSets<ReadbackDatabase>(database).AddAsync(
                    Key,
                    "b",
                    Value("b"),
                    Token
                )
            );

            Assert.Empty(database.ChangeTracker.Entries<OutboxMessageRecord>());
            Assert.Empty(database.ChangeTracker.Entries<ContributionRecord>());
            await transaction.RollbackAsync(Token);
        }

        await using var read = Open(connection);
        var head = await read.Set<ContributionSetRecord>().AsNoTracking().SingleAsync(Token);
        Assert.Equal(ContributionSetState.Open, head.State);
        Assert.Equal(2, head.Revision);
        Assert.Equal("a", (await read.Set<ContributionRecord>().SingleAsync(Token)).ContributorId);
        Assert.Empty(await read.Set<OutboxMessageRecord>().ToArrayAsync(Token));
        Assert.Equal(retained, await RetainedAsync(connection));
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = Open(connection))
            await database.Database.EnsureCreatedAsync(Token);

        var completion = new OutgoingMessage(
            Guid.NewGuid(),
            "selected-route",
            "consumer.completed",
            1,
            JsonSerializer.SerializeToElement(new { body = "retained" })
        );
        await WriteAsync(connection, database =>
        {
            new PostgresContributionSets<ReadbackDatabase>(database).Register(
                Key,
                new(["a", "b"], 2, completion, null)
            );
            return Task.FromResult(true);
        });
        return connection;
    }

    private static Task<ContributionResult> AddAsync(string connection, string contributor) =>
        WriteAsync(connection, database =>
            new PostgresContributionSets<ReadbackDatabase>(database).AddAsync(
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

    // Digest of the retained completion column, so a failed completion leaves it unchanged.
    private static async Task<string> RetainedAsync(string connection)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT md5(completion::text) FROM readback.contribution_sets",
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

    private static ReadbackDatabase Open(string connection) =>
        new(new DbContextOptionsBuilder<ReadbackDatabase>().UseNpgsql(connection).Options);

    private sealed class ReadbackDatabase(DbContextOptions<ReadbackDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigurePostgresOutbox("readback", "outbox");
            model.ConfigurePostgresDueIntents("readback");
            model.ConfigurePostgresContributions("readback");
        }

        public override async Task<int> SaveChangesAsync(
            bool acceptAllChangesOnSuccess,
            CancellationToken cancellationToken = default
        )
        {
            await this.ValidateContributionChangesAsync(cancellationToken);

            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
    }
}
