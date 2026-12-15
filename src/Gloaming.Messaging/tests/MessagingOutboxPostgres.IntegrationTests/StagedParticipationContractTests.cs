using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// The lease, pin, latch and stored-read contracts each capability gets from the shared
// staged-participation API. Every case stages only the named capability's own participant, so
// only that capability's save guard can reject it.
[Collection("Messaging PostgreSQL")]
public sealed class StagedParticipationContractTests(PostgreSqlFixture postgres)
{
    private const string DueIntents = "due-intent";
    private const string Contributions = "contribution";
    private const string Recurrence = "recurrence";
    private static readonly DateTimeOffset Due = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task APooledContextStartsEachLeaseWithFreshParticipation(
        string capability,
        bool asynchronous
    )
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
                Stage(first, capability, 1);
                await SaveAsync(first, asynchronous);
                await transaction.CommitAsync(Token);
            }

            // The pinned transaction has ended, so this operation fails and latches its lease.
            Assert.Throws<InvalidOperationException>(() => Stage(first, capability, 2));
        }

        await using (var second = pool.CreateDbContext())
        {
            Assert.Same(first, second);
            Assert.NotEqual(lease, second.ContextId);
            await using var transaction = await second.Database.BeginTransactionAsync(Token);
            Stage(second, capability, 3);
            await SaveAsync(second, asynchronous);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(2, await CountAsync(connection, capability));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ASaveUnderAReplacedTransactionIsRejected(string capability, bool asynchronous)
    {
        string connection = await SetupAsync();
        await using var database = new ParticipationDatabase(Options(connection));
        await using (var original = await database.Database.BeginTransactionAsync(Token))
        {
            Stage(database, capability, 1);
            await original.CommitAsync(Token);
        }

        await using (var replacement = await database.Database.BeginTransactionAsync(Token))
        {
            Assert.Equal(
                $"Save {capability} proposals in their original native transaction.",
                await RejectedAsync(database, asynchronous)
            );
            await replacement.RollbackAsync(Token);
        }

        Assert.Equal(0, await CountAsync(connection, capability));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AFailedOperationRejectsALaterSaveInTheSameTransaction(
        string capability,
        bool asynchronous
    )
    {
        string connection = await SetupAsync();
        await using var database = new ParticipationDatabase(Options(connection));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Stage(database, capability, 1);

        // Repeating a tracked key fails before it stages anything else.
        Assert.Throws<InvalidOperationException>(() => Stage(database, capability, 1));

        Assert.Equal(
            $"Dispose failed {capability} operation state before recovery.",
            await RejectedAsync(database, asynchronous)
        );
        await transaction.RollbackAsync(Token);
        Assert.Equal(0, await CountAsync(connection, capability));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AnUnsavedParticipantMarkedUnchangedIsRejected(
        string capability,
        bool asynchronous
    )
    {
        string connection = await SetupAsync();
        await using var database = new ParticipationDatabase(Options(connection));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Stage(database, capability, 1);
        database.ChangeTracker.Entries().Single(entry => entry.State == EntityState.Added).State =
            EntityState.Unchanged;

        Assert.Equal(
            $"An unchanged {capability} participant must already match stored values in the original transaction.",
            await RejectedAsync(database, asynchronous)
        );
        await transaction.RollbackAsync(Token);
        Assert.Equal(0, await CountAsync(connection, capability));
    }

    // EF's wrapper stays current when its native transaction ends underneath it. The requirement
    // rejects that transaction at staging and at save, with the capability's message, and latches.
    [Theory]
    [MemberData(nameof(NativeEndings))]
    public async Task ANativelyEndedTransactionIsRejectedAndLatches(
        string capability,
        string ending,
        string step
    )
    {
        string connection = await SetupAsync();
        await using var database = new ParticipationDatabase(Options(connection));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (step != "stage")
            Stage(database, capability, 1);

        var native = transaction.GetDbTransaction();
        switch (ending)
        {
            case "commit":
                await native.CommitAsync(Token);
                break;
            case "rollback":
                await native.RollbackAsync(Token);
                break;
            default:
                await native.DisposeAsync();
                break;
        }

        Assert.Equal(
            $"Use the original active native ReadCommitted transaction, with no ambient or enlisted transaction, for {capability} operations.",
            step == "stage"
                ? Assert
                    .Throws<InvalidOperationException>(() => Stage(database, capability, 2))
                    .Message
                : await RejectedAsync(database, step == "save-async")
        );
        // A staging failure latches the capability's scope, which the next save reports; a rejected
        // save faults the save coordinator, which rejects the next save before any guard runs.
        Assert.Equal(
            step == "stage"
                ? $"Dispose failed {capability} operation state before recovery."
                : "Discard a failed capability operation; nested saving is unsupported.",
            await RejectedAsync(database, asynchronous: true)
        );
        Assert.Equal(0, await CountAsync(connection, capability));
    }

    public static TheoryData<string, string, string> NativeEndings()
    {
        TheoryData<string, string, string> cases = [];
        foreach (string capability in new[] { DueIntents, Contributions, Recurrence })
        foreach (string ending in new[] { "commit", "rollback", "dispose" })
        foreach (string step in new[] { "stage", "save", "save-async" })
            cases.Add(capability, ending, step);

        return cases;
    }

    public static TheoryData<string, bool> Cases()
    {
        TheoryData<string, bool> cases = [];
        foreach (string capability in new[] { DueIntents, Contributions, Recurrence })
        {
            cases.Add(capability, false);
            cases.Add(capability, true);
        }

        return cases;
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = new ParticipationDatabase(Options(connection));
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    // Each operation stages exactly one participant of its own capability.
    private static void Stage(ParticipationDatabase database, string capability, int number)
    {
        var id = Guid.Parse($"00000000-0000-0000-0000-{number:D12}");
        switch (capability)
        {
            case DueIntents:
                new PostgresDueIntents<ParticipationDatabase>(database).Stage(
                    new("participation", id, id),
                    Due,
                    Message(id)
                );
                break;
            case Contributions:
                new PostgresContributionSets<ParticipationDatabase>(database).Register(
                    new("participation", id, id),
                    new(["a"], 1, Message(id), null)
                );
                break;
            default:
                new PostgresRecurringIntents<ParticipationDatabase>(database).Register(
                    new("participation", id, id),
                    RecurrenceDefinition.Every(
                        "participation-v1",
                        Due,
                        TimeSpan.FromMinutes(5),
                        MissedOccurrences.Skip
                    )
                );
                break;
        }
    }

    private static async Task<int> CountAsync(string connection, string capability)
    {
        await using var read = new ParticipationDatabase(Options(connection));
        int count = capability switch
        {
            DueIntents => await read.Set<DueIntentRecord>().CountAsync(Token),
            Contributions => await read.Set<ContributionSetRecord>().CountAsync(Token),
            _ => await read.Set<RecurringIntentRecord>().CountAsync(Token),
        };
        Assert.Equal(
            capability == DueIntents ? count : 0,
            await read.Set<DueIntentRecord>().CountAsync(Token)
        );
        Assert.Equal(0, await read.Set<OutboxMessageRecord>().CountAsync(Token));
        return count;
    }

    private static OutgoingMessage Message(Guid id) =>
        new(id, "participation", "participation.due", 1, JsonSerializer.SerializeToElement(id));

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresContributions<ParticipationDatabase>()
        .AddPostgresRecurrence<ParticipationDatabase>()
        .BuildServiceProvider();

    // Each call builds new options, and so a new save coordinator. The pool keeps one set, which
    // serves because no pooled lease fails a save.
    private static DbContextOptions<ParticipationDatabase> Options(string connection) =>
        new DbContextOptionsBuilder<ParticipationDatabase>()
            .UseNpgsql(connection)
            .ConfigureGloamingCapabilities<ParticipationDatabase>(Capabilities)
            .Options;

    private static Task<int> SaveAsync(ParticipationDatabase database, bool asynchronous) =>
        asynchronous ? database.SaveChangesAsync(Token) : Task.FromResult(database.SaveChanges());

    private static async Task<string> RejectedAsync(
        ParticipationDatabase database,
        bool asynchronous
    ) =>
        (
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SaveAsync(database, asynchronous)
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
            modelBuilder.ConfigurePostgresRecurrence("participation");
        }
    }
}
