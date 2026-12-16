using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.ContributionsPostgres.IntegrationTests;

// Runs the staged-participation contract with contribution sets. The due-intent and recurrence
// suites end the native transaction the other two ways.
public sealed class ContributionParticipationTests(PostgreSqlFixture postgres)
    : StagedParticipationContract<ContributionParticipationTests.ParticipationDatabase>
{
    protected override string Capability => "contribution";

    // EF's wrapper stays current when its native transaction ends underneath it. A save rejects
    // a natively rolled-back transaction with this capability's message, and the save coordinator
    // then rejects the next save before any guard runs.
    [Fact]
    public async Task ANativelyRolledBackTransactionIsRejectedAtSaveAndLatches()
    {
        string connection = await SetupAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Stage(database, 1);
        await transaction.GetDbTransaction().RollbackAsync(Token);

        Assert.Equal(
            $"Use the original active native ReadCommitted transaction, with no ambient or enlisted transaction, for {Capability} operations.",
            await RejectedAsync(database, asynchronous: false)
        );
        Assert.Equal(
            "Discard a failed capability operation; nested saving is unsupported.",
            await RejectedAsync(database, asynchronous: true)
        );
        Assert.Equal(0, await CountAsync(connection));
    }

    protected override async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = Open(connection);
        await database.Database.EnsureCreatedAsync(Token);
        await database.CreateOutboxAsync(OutboxTable, Token);
        return connection;
    }

    // The module's outbox, created from the storage DDL beside the EF schema.
    private static readonly StorageTable OutboxTable = new("participation", "outbox");

    // Each operation registers exactly one contribution set.
    protected override void Stage(ParticipationDatabase database, int number)
    {
        var id = Guid.Parse($"00000000-0000-0000-0000-{number:D12}");
        new PostgresContributionSets<ParticipationDatabase>(
            database,
            new PostgresOutbox<ParticipationDatabase>(OutboxTable)
        ).Register(
            new("participation", id, id),
            new(
                ["a"],
                1,
                new(
                    id,
                    "participation",
                    "participation.due",
                    1,
                    JsonSerializer.SerializeToElement(id)
                ),
                null
            )
        );
    }

    protected override async Task<int> CountAsync(string connection)
    {
        await using var read = Open(connection);
        Assert.Equal(0, await read.Set<DueIntentRecord>().CountAsync(Token));
        Assert.Equal(0, await read.Set<OutboxRow>().CountAsync(Token));
        return await read.Set<ContributionSetRecord>().CountAsync(Token);
    }

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresContributions<ParticipationDatabase>()
        .BuildServiceProvider();

    protected override DbContextOptions<ParticipationDatabase> Options(string connection) =>
        new DbContextOptionsBuilder<ParticipationDatabase>()
            .UseNpgsql(connection)
            .ConfigureGloamingCapabilities<ParticipationDatabase>(Capabilities)
            .Options;

    protected override ParticipationDatabase Open(string connection) => new(Options(connection));

    // Pooling reuses one instance across leases.
    public sealed class ParticipationDatabase(DbContextOptions<ParticipationDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.MapOutboxRows("participation", "outbox");
            modelBuilder.ConfigurePostgresDueIntents("participation");
            modelBuilder.ConfigurePostgresContributions("participation");
        }
    }
}
