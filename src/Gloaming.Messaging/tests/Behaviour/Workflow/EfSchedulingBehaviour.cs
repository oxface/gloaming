using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A module on EF Core that saves its own row, moves its reminders and plans its recurring work in
// one transaction of its context, through each database's EF provider.
public abstract class EfSchedulingBehaviour(
    TestDatabase provider,
    StorageTable outboxTable,
    StorageTable dueIntentTable,
    StorageTable recurringIntentTable
)
{
    private const string Scope = "billing";

    // Planning at Due passes over the occurrence at that instant and stages the next one.
    private static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);
    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Due,
        TimeSpan.FromHours(1)
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The DDL text of the outbox, the due intents and the recurring intents that the stores use.
    protected abstract string SchedulingTablesSql { get; }

    protected abstract IDueIntents<WorkflowDatabase> DueIntents { get; }

    protected abstract IRecurringIntents<WorkflowDatabase> Recurrence { get; }

    // The stores write at once on the context's transaction, so they need no save, and a save that
    // fails after them takes their rows back with it: the same change then does the same again, and
    // plans the same message ID.
    [Fact]
    public async Task SchedulingWrites_BesideASave_LastOnlyWhenTheSaveSucceeds()
    {
        string connection = await DatabaseAsync();
        var existing = Guid.NewGuid();
        var suppressed = Key();
        var released = Key();
        var staged = Key();
        var generation = new RecurringIntentKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        var release = Reminder(Guid.NewGuid());
        await SaveAsync(existing, async transaction =>
        {
            await DueIntents.StageAsync(
                transaction,
                suppressed,
                Due,
                Reminder(Guid.NewGuid()),
                Token
            );
            await DueIntents.StageAsync(transaction, released, Due, release, Token);
        });

        List<Guid> planned = [];
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            SaveAsync(existing, ChangeAsync)
        );
        Assert.True(provider.IsUniqueViolation((DbException)failure.InnerException!));
        await AssertRowsAsync(outbox: 0, dueIntents: 2, recurring: 0);
        await SaveAsync(Guid.NewGuid(), ChangeAsync);
        await AssertRowsAsync(outbox: 1, dueIntents: 4, recurring: 1);

        Assert.Equal(2, planned.Count);
        Assert.Equal(planned[0], planned[1]);
        await using var observer = Context(connection);
        Assert.Equal(2, await observer.Set<Note>().CountAsync(Token));

        async Task AssertRowsAsync(int outbox, int dueIntents, int recurring)
        {
            await using var read = Context(connection);
            Assert.Equal(outbox, await CountAsync(read, outboxTable));
            Assert.Equal(dueIntents, await CountAsync(read, dueIntentTable));
            Assert.Equal(recurring, await CountAsync(read, recurringIntentTable));
        }

        async Task ChangeAsync(DbTransaction transaction)
        {
            Assert.Equal(
                DueIntentSuppression.Suppressed,
                await DueIntents.SuppressAsync(transaction, suppressed, Token)
            );
            Assert.Equal(
                [release.MessageId],
                await DueIntents.ReleaseAsync(transaction, Scope, Due, 10, Token)
            );
            await DueIntents.StageAsync(
                transaction,
                staged,
                Due.AddDays(1),
                Reminder(Guid.NewGuid()),
                Token
            );
            await Recurrence.RegisterAsync(
                transaction,
                generation,
                Hourly,
                MissedOccurrences.Skip,
                Token
            );
            Assert.Equal(
                new(1, 0, false),
                await Recurrence.PlanAsync(
                    transaction,
                    generation,
                    Hourly,
                    MissedOccurrences.Skip,
                    Due,
                    10,
                    new EnvelopeFactory(occurrence =>
                    {
                        planned.Add(occurrence.MessageId);
                        return Reminder(occurrence.MessageId);
                    }),
                    Token
                )
            );
        }

        async Task SaveAsync(Guid note, Func<DbTransaction, Task> write)
        {
            await using var database = Context(connection);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await write(transaction.GetDbTransaction());
            database.Add(new Note(note));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }
    }

    private Task<int> CountAsync(WorkflowDatabase database, StorageTable table)
    {
        string sql =
            "SELECT CAST(COUNT(*) AS int) AS \"Value\" FROM "
            + provider.Table(table.Schema, table.Name);
        return database.Database.SqlQueryRaw<int>(sql).SingleAsync(Token);
    }

    private async Task<string> DatabaseAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using (var database = Context(connection))
            await database.Database.EnsureCreatedAsync(Token);

        await using var tables = provider.Connect(connection);
        await tables.OpenAsync(Token);
        await using var command = tables.CreateCommand();
        command.CommandText = SchedulingTablesSql;
        await command.ExecuteNonQueryAsync(Token);
        return connection;
    }

    private WorkflowDatabase Context(string connection) =>
        new(provider.Use(new DbContextOptionsBuilder<WorkflowDatabase>(), connection).Options);

    private static DueIntentKey Key() => new(Scope, Guid.NewGuid(), Guid.NewGuid());

    private static OutgoingMessage Reminder(Guid id) =>
        new(id, "billing.route", "billing.reminder", 1, JsonElement.Parse("{}"));
}
