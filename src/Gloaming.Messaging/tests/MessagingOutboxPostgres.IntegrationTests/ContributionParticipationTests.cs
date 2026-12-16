using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// ADR 0047's lease, pin, latch and transaction-requirement rules are proven once, without a
// database, in EntityFrameworkCore.Tests. These cases prove that contribution sets take part
// in each rule under their own name, and prove the stored read, which needs a database.
[Collection("Messaging PostgreSQL")]
public sealed class ContributionParticipationTests(PostgreSqlFixture postgres)
{
    private const string Capability = "contribution";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APooledContextStartsEachLeaseWithFreshParticipation()
    {
        string connection = await SetupAsync();
        var pool = new PooledDbContextFactory<ParticipationDatabase>(Options(connection));
        DbContextId lease;
        ParticipationDatabase first;
        await using (first = pool.CreateDbContext())
        {
            lease = first.ContextId;
            await using (var transaction = await first.Database.BeginTransactionAsync(Token))
            {
                Stage(first, 1);
                await first.SaveChangesAsync(Token);
                await transaction.CommitAsync(Token);
            }

            // The pinned transaction has ended, so this operation fails and latches its lease.
            Assert.Throws<InvalidOperationException>(() => Stage(first, 2));
        }

        await using (var second = pool.CreateDbContext())
        {
            Assert.Same(first, second);
            Assert.NotEqual(lease, second.ContextId);
            await using var transaction = await second.Database.BeginTransactionAsync(Token);
            Stage(second, 3);
            await second.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(2, await CountAsync(connection));
    }

    [Fact]
    public async Task ASaveUnderAReplacedTransactionIsRejected()
    {
        string connection = await SetupAsync();
        await using var database = new ParticipationDatabase(Options(connection));
        await using (var original = await database.Database.BeginTransactionAsync(Token))
        {
            Stage(database, 1);
            await original.CommitAsync(Token);
        }

        await using (var replacement = await database.Database.BeginTransactionAsync(Token))
        {
            Assert.Equal(
                $"Save {Capability} proposals in their original native transaction.",
                await RejectedAsync(database, asynchronous: true)
            );
            await replacement.RollbackAsync(Token);
        }

        Assert.Equal(0, await CountAsync(connection));
    }

    [Fact]
    public async Task AFailedOperationRejectsALaterSaveInTheSameTransaction()
    {
        string connection = await SetupAsync();
        await using var database = new ParticipationDatabase(Options(connection));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Stage(database, 1);

        // Repeating a tracked key fails before it stages anything else.
        Assert.Throws<InvalidOperationException>(() => Stage(database, 1));

        Assert.Equal(
            $"Dispose failed {Capability} operation state before recovery.",
            await RejectedAsync(database, asynchronous: true)
        );
        await transaction.RollbackAsync(Token);
        Assert.Equal(0, await CountAsync(connection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnsavedParticipantMarkedUnchangedIsRejected(bool asynchronous)
    {
        string connection = await SetupAsync();
        await using var database = new ParticipationDatabase(Options(connection));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Stage(database, 1);
        database.ChangeTracker.Entries().Single(entry => entry.State == EntityState.Added).State =
            EntityState.Unchanged;

        Assert.Equal(
            $"An unchanged {Capability} participant must already match stored values in the original transaction.",
            await RejectedAsync(database, asynchronous)
        );
        await transaction.RollbackAsync(Token);
        Assert.Equal(0, await CountAsync(connection));
    }

    // EF's wrapper stays current when its native transaction ends underneath it. A save rejects
    // a natively rolled-back transaction with this capability's message, and the save coordinator
    // then rejects the next save before any guard runs. The due-intent and recurrence cases end
    // the transaction the other two ways.
    [Fact]
    public async Task ANativelyRolledBackTransactionIsRejectedAtSaveAndLatches()
    {
        string connection = await SetupAsync();
        await using var database = new ParticipationDatabase(Options(connection));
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

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = new ParticipationDatabase(Options(connection));
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    // Each operation registers exactly one contribution set.
    private static void Stage(ParticipationDatabase database, int number)
    {
        var id = Guid.Parse($"00000000-0000-0000-0000-{number:D12}");
        new PostgresContributionSets<ParticipationDatabase>(database).Register(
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

    private static async Task<int> CountAsync(string connection)
    {
        await using var read = new ParticipationDatabase(Options(connection));
        Assert.Equal(0, await read.Set<DueIntentRecord>().CountAsync(Token));
        Assert.Equal(0, await read.Set<OutboxMessageRecord>().CountAsync(Token));
        return await read.Set<ContributionSetRecord>().CountAsync(Token);
    }

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresContributions<ParticipationDatabase>()
        .BuildServiceProvider();

    // The pool keeps one set of options; its save coordinator gives each lease its own operation.
    private static DbContextOptions<ParticipationDatabase> Options(string connection) =>
        new DbContextOptionsBuilder<ParticipationDatabase>()
            .UseNpgsql(connection)
            .ConfigureGloamingCapabilities<ParticipationDatabase>(Capabilities)
            .Options;

    private static async Task<string> RejectedAsync(
        ParticipationDatabase database,
        bool asynchronous
    ) =>
        (
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                asynchronous
                    ? database.SaveChangesAsync(Token)
                    : Task.FromResult(database.SaveChanges())
            )
        ).Message;

    // Pooling reuses one instance across leases.
    public sealed class ParticipationDatabase(DbContextOptions<ParticipationDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigurePostgresOutbox("participation", "outbox");
            modelBuilder.ConfigurePostgresDueIntents("participation");
            modelBuilder.ConfigurePostgresContributions("participation");
        }
    }
}
