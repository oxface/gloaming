using System.Data.Common;
using System.Text.Json;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A module on EF Core that saves its own row and closes a contribution set in one transaction of its
// context, through each database's EF provider.
public abstract class EfContributionBehaviour(
    TestDatabase provider,
    StorageTable setTable,
    StorageTable contributionTable,
    StorageTable outboxTable,
    StorageTable dueIntentTable
) : EfSchedulingSuite(provider)
{
    protected abstract IContributionSets<WorkflowDatabase> Contributions { get; }

    // The store writes at once on the context's transaction, so it needs no save, and a save that
    // fails after it takes its rows back with it: the same change then does the same again.
    [Fact]
    public async Task ContributionWrites_BesideASave_LastOnlyWhenTheSaveSucceeds()
    {
        string connection = await DatabaseAsync();
        var existing = Guid.NewGuid();
        var key = new ContributionSetKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        var definition = new ContributionSetDefinition(
            ["ana"],
            1,
            Reminder(Guid.NewGuid()),
            new(Due, Reminder(Guid.NewGuid()), Reminder(Guid.NewGuid()))
        );
        await SaveAsync(connection, existing, _ => Task.CompletedTask);

        await SaveFailsAsync(connection, existing, ChangeAsync);
        await AssertRowsAsync(0);
        await SaveAsync(connection, Guid.NewGuid(), ChangeAsync);
        await AssertRowsAsync(1);

        await using var observer = Context(connection);
        Assert.Equal(2, await observer.Set<Note>().CountAsync(Token));

        // The set, its contribution, its notice and its suppressed timeout signal.
        async Task AssertRowsAsync(int each)
        {
            await using var read = Context(connection);
            foreach (
                var table in new[] { setTable, contributionTable, outboxTable, dueIntentTable }
            )
                Assert.Equal(each, await CountAsync(read, table));
        }

        async Task ChangeAsync(DbTransaction transaction)
        {
            await Contributions.RegisterAsync(transaction, key, definition, Token);
            Assert.Equal(
                ContributionResult.Completed,
                await Contributions.AddAsync(
                    transaction,
                    key,
                    "ana",
                    new("billing.answer", 1, JsonElement.Parse("{}")),
                    Token
                )
            );
        }
    }
}
