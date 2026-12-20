using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.Messaging.TestSupport;

// ADR 0047's lease, pin, latch and transaction-requirement rules are proven once, without a
// database, in EntityFrameworkCore.Tests. A capability suite derives from this contract to prove
// that its own operations take part in each rule under its own name, and that its stored read
// rejects an unsaved participant, which needs a database. The suite adds one case of its own that
// ends the native transaction underneath EF, each capability a different way.
public abstract class StagedParticipationContract<TContext>
    where TContext : DbContext
{
    // The capability name that every rejection message carries.
    protected abstract string Capability { get; }

    // Creates a database with the capability's schema and returns its connection string.
    protected abstract Task<string> SetupAsync();

    // Installs the capability through the save coordinator; a pool keeps one set of options.
    protected abstract DbContextOptions<TContext> Options(string connection);

    protected abstract TContext Open(string connection);

    // Stages one operation that adds exactly one capability row, numbered by the caller.
    protected abstract void Stage(TContext database, int number);

    // Counts the capability's stored rows, after checking that composed capabilities stored none.
    protected abstract Task<int> CountAsync(string connection);

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APooledContextStartsEachLeaseWithFreshParticipation()
    {
        string connection = await SetupAsync();
        var pool = new PooledDbContextFactory<TContext>(Options(connection));
        DbContextId lease;
        TContext first;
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
            Assert.Equal(
                $"Use the original active native ReadCommitted transaction, with no ambient or enlisted transaction, for {Capability} operations.",
                Assert.Throws<InvalidOperationException>(() => Stage(first, 2)).Message
            );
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
        await using var database = Open(connection);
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
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Stage(database, 1);

        // Repeating a tracked key fails before it stages anything else. Each capability names
        // its own key, so the common part of the rule is asserted.
        Assert.StartsWith(
            "Use a fresh stored observation once per complete ",
            Assert.Throws<InvalidOperationException>(() => Stage(database, 1)).Message,
            StringComparison.Ordinal
        );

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
        await using var database = Open(connection);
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

    protected static async Task<string> RejectedAsync(TContext database, bool asynchronous) =>
        (
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                asynchronous
                    ? database.SaveChangesAsync(Token)
                    : Task.FromResult(database.SaveChanges())
            )
        ).Message;
}
