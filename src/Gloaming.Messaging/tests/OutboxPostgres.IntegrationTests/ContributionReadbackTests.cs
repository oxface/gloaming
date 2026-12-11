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

    [Theory]
    [InlineData("depth")]
    [InlineData("budget")]
    [InlineData("name")]
    public async Task CompletionRebuildsItsRetainedEnvelopeThroughAdmission(string defect)
    {
        string connection = await SetupAsync();
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a"));
        await CorruptAsync(connection, defect);
        string retained = await RetainedAsync(connection);

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var completion = new PostgresContributionSets<ReadbackDatabase>(database).AddAsync(
                Key,
                "b",
                Value("b"),
                Token
            );
            if (defect == "name")
                await Assert.ThrowsAnyAsync<ArgumentException>(() => completion);
            else
                await Assert.ThrowsAnyAsync<JsonException>(() => completion);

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

    // Each defect passes the retained envelope protocol and fails only envelope admission.
    private static Task CorruptAsync(string connection, string defect)
    {
        (string path, string value) = defect switch
        {
            "depth" => ("{Message,Payload}", new string('[', 70) + new string(']', 70)),
            "budget" => (
                "{Message,Payload}",
                $"[{string.Join(",", Enumerable.Repeat("1e131000", 9))}]"
            ),
            _ => ("{Message,MessageName}", "\"\""),
        };
        return SqlAsync(
            connection,
            $"UPDATE readback.contribution_sets SET completion = jsonb_set(completion, '{path}', '{value}'::jsonb)"
        );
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
