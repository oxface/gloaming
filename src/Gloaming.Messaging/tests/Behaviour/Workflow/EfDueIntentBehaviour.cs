using System.Data.Common;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A module on EF Core that saves its own row and moves its reminders in one transaction of its
// context, through each database's EF provider.
public abstract class EfDueIntentBehaviour(
    TestDatabase provider,
    StorageTable outboxTable,
    StorageTable dueIntentTable
) : EfSchedulingSuite(provider)
{
    protected abstract IDueIntents<WorkflowDatabase> DueIntents { get; }

    // The store writes at once on the context's transaction, so it needs no save, and a save that
    // fails after it takes its rows back with it: the same change then does the same again.
    [Fact]
    public async Task DueIntentWrites_BesideASave_LastOnlyWhenTheSaveSucceeds()
    {
        string connection = await DatabaseAsync();
        var existing = Guid.NewGuid();
        var suppressed = Key();
        var released = Key();
        var staged = Key();
        var release = Reminder(Guid.NewGuid());
        await SaveAsync(connection, existing, async transaction =>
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

        await SaveFailsAsync(connection, existing, ChangeAsync);
        await AssertRowsAsync(outbox: 0, dueIntents: 2);
        await SaveAsync(connection, Guid.NewGuid(), ChangeAsync);
        await AssertRowsAsync(outbox: 1, dueIntents: 3);

        await using var observer = Context(connection);
        Assert.Equal(2, await observer.Set<Note>().CountAsync(Token));

        async Task AssertRowsAsync(int outbox, int dueIntents)
        {
            await using var read = Context(connection);
            Assert.Equal(outbox, await CountAsync(read, outboxTable));
            Assert.Equal(dueIntents, await CountAsync(read, dueIntentTable));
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
        }
    }
}
