using System.Text.Json;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Postgres.Tests;

// A module on EF Core: it saves its own row and moves its reminder in one transaction of its
// context. The stores write at once on that transaction, so a commit needs no save for them.
public sealed class EfContextDueIntentTests(PostgreSqlFixture postgres)
{
    private const string Scope = "admitted-organization";
    private static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);
    private static readonly StorageTable OutboxTable = new("personnel", "outbox");
    private static readonly StorageTable DueIntentTable = new("personnel", "due_intents");
    private static readonly PostgresDueIntents<PersonnelDatabase> Intents = new(
        DueIntentTable,
        OutboxTable
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DueIntent_ReplacedWithTheBusinessChange_ReleasesOnlyTheNewMessage()
    {
        string connection = await SetupAsync();
        var id = await OpenAsync(connection);
        var replacement = await WriteAsync(connection, async (database, transaction) =>
        {
            var probation = await database.Probations.SingleAsync(row => row.Id == id, Token);
            Assert.Equal(
                DueIntentSuppression.Suppressed,
                await Intents.SuppressAsync(transaction, Key(probation), Token)
            );
            probation.DueAt = Due.AddDays(7);
            probation.ReminderId = Guid.NewGuid();
            var reminder = Reminder(probation);
            await Intents.StageAsync(transaction, Key(probation), probation.DueAt, reminder, Token);
            await database.SaveChangesAsync(Token);
            return reminder.MessageId;
        });

        Assert.Empty(await ReleaseAsync(connection, Due));
        Assert.Equal([replacement], await ReleaseAsync(connection, Due.AddDays(7)));
        await using var read = new PersonnelDatabase(connection);
        Assert.Equal(replacement, (await read.Set<OutboxRow>().SingleAsync(Token)).MessageId);
        Assert.Equal(Due.AddDays(7), (await read.Probations.SingleAsync(Token)).DueAt);
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = new PersonnelDatabase(connection);
        await database.Database.EnsureCreatedAsync(Token);
        await database.CreateOutboxAsync(OutboxTable, Token);
        await database.CreateDueIntentsAsync(DueIntentTable, Token);
        return connection;
    }

    private static Task<Guid> OpenAsync(string connection) =>
        WriteAsync(connection, async (database, transaction) =>
        {
            var probation = new Probation
            {
                Id = Guid.NewGuid(),
                ReminderId = Guid.NewGuid(),
                DueAt = Due,
                Assignee = "assigned-hr",
            };
            database.Probations.Add(probation);
            await Intents.StageAsync(
                transaction,
                Key(probation),
                probation.DueAt,
                Reminder(probation),
                Token
            );
            await database.SaveChangesAsync(Token);
            return probation.Id;
        });

    private static Task<IReadOnlyList<Guid>> ReleaseAsync(
        string connection,
        DateTimeOffset cutoff
    ) =>
        WriteAsync(connection, (_, transaction) =>
            Intents.ReleaseAsync(transaction, Scope, cutoff, 100, Token)
        );

    private static async Task<T> WriteAsync<T>(
        string connection,
        Func<PersonnelDatabase, System.Data.Common.DbTransaction, Task<T>> operation
    )
    {
        await using var database = new PersonnelDatabase(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var result = await operation(database, transaction.GetDbTransaction());
        await transaction.CommitAsync(Token);
        return result;
    }

    // Every change of the date or assignee selects another occurrence.
    private static DueIntentKey Key(Probation probation) =>
        new(Scope, probation.Id, probation.ReminderId);

    private static OutgoingMessage Reminder(Probation probation) =>
        new(
            Guid.NewGuid(),
            "personnel.reminder",
            "personnel.probation-reminder",
            1,
            JsonSerializer.SerializeToElement(new { probation.Id, probation.ReminderId })
        );

    private sealed class PersonnelDatabase(string connection) : DbContext
    {
        public DbSet<Probation> Probations => Set<Probation>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseNpgsql(connection);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Probation>().ToTable("probations", "personnel");
            // Read-only views, for the assertions.
            modelBuilder.MapOutboxRows(OutboxTable.Schema, OutboxTable.Name);
            modelBuilder.MapDueIntentRows(DueIntentTable.Schema, DueIntentTable.Name);
        }
    }

    private sealed class Probation
    {
        public Guid Id { get; set; }
        public Guid ReminderId { get; set; }
        public DateTimeOffset DueAt { get; set; }
        public required string Assignee { get; set; }
    }
}
