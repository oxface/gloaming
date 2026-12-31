using System.Data.Common;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A module on EF Core that saves its own row and plans its recurring work in one transaction of its
// context, through each database's EF provider.
public abstract class EfRecurrenceBehaviour(
    TestDatabase provider,
    StorageTable dueIntentTable,
    StorageTable recurringIntentTable
) : EfSchedulingSuite(provider)
{
    // Planning at Due passes over the occurrence at that instant and stages the next one.
    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Due,
        TimeSpan.FromHours(1)
    );

    protected abstract IRecurringIntents<WorkflowDatabase> Recurrence { get; }

    // The store writes at once on the context's transaction, so it needs no save, and a save that
    // fails after it takes its rows back with it: the same change then does the same again, and
    // plans the same message ID.
    [Fact]
    public async Task RecurrenceWrites_BesideASave_LastOnlyWhenTheSaveSucceeds()
    {
        string connection = await DatabaseAsync();
        var existing = Guid.NewGuid();
        var generation = new RecurringIntentKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await SaveAsync(connection, existing, _ => Task.CompletedTask);

        List<Guid> planned = [];
        await SaveFailsAsync(connection, existing, ChangeAsync);
        await AssertRowsAsync(dueIntents: 0, recurring: 0);
        await SaveAsync(connection, Guid.NewGuid(), ChangeAsync);
        await AssertRowsAsync(dueIntents: 1, recurring: 1);

        Assert.Equal(2, planned.Count);
        Assert.Equal(planned[0], planned[1]);
        await using var observer = Context(connection);
        Assert.Equal(2, await observer.Set<Note>().CountAsync(Token));

        async Task AssertRowsAsync(int dueIntents, int recurring)
        {
            await using var read = Context(connection);
            Assert.Equal(dueIntents, await CountAsync(read, dueIntentTable));
            Assert.Equal(recurring, await CountAsync(read, recurringIntentTable));
        }

        async Task ChangeAsync(DbTransaction transaction)
        {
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
    }
}
