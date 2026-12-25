using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Auditing.Behaviour;

// The audit guard's behaviour on each database; each database suite derives it once.
public abstract class GuardBehaviour(TestDatabase provider)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void AuditStaging_WithoutAnAuditModelOrATransaction_IsRejectedBeforeConnecting()
    {
        string unreachable = provider.UnreachableConnection;
        using var bare = new BareDatabase(
            provider.Use(new DbContextOptionsBuilder<BareDatabase>(), unreachable).Options
        );
        Assert.Throws<InvalidOperationException>(() => new EfAudit<BareDatabase>(bare));
        using var mapped = AuditDatabase.Open(provider, unreachable);
        Assert.Throws<InvalidOperationException>(() =>
            new EfAudit<AuditDatabase>(mapped).Stage(AuditConsumer.Entry())
        );
        Assert.Empty(mapped.ChangeTracker.Entries());
    }

    // An execution strategy runs the operation again on the same context, which still tracks the
    // failed attempt's audit: the attempt failed before its save, or after a save that left the
    // changes unaccepted.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedAudit_OfAFailedAttempt_IsRejectedOnTheRetry(bool savedUnaccepted)
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Changed once" });
        int attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RetryOnceStrategy(database).ExecuteAsync(async () =>
            {
                attempts++;
                await using var transaction = await database.Database.BeginTransactionAsync(Token);
                new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
                if (attempts == 1 && !savedUnaccepted)
                    throw new TimeoutException();

                await database.SaveChangesAsync(acceptAllChangesOnSuccess: false, Token);
                if (attempts == 1)
                    throw new TimeoutException();

                await transaction.CommitAsync(Token);
            })
        );

        Assert.Equal(2, attempts);
        await AssertEmptyAsync(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedAudit_AfterItsTransactionRolledBack_IsRejectedOnALaterSave(
        bool laterTransaction
    )
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using (var original = await database.Database.BeginTransactionAsync(Token))
        {
            database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Audited" });
            await database.SaveChangesAsync(Token);
            new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
            await original.RollbackAsync(Token);
        }

        await using var next = laterTransaction
            ? await database.Database.BeginTransactionAsync(Token)
            : null;
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Unrelated" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));

        if (next is not null)
            await next.CommitAsync(Token);

        await AssertEmptyAsync(connection);
    }

    [Fact]
    public async Task StagedAudit_OfARefusedBusinessRow_IsRejectedOnTheHandlersSave()
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        var refused = new BusinessRow { Id = Guid.NewGuid(), Name = "" };
        await using (await database.Database.BeginTransactionAsync(Token))
        {
            database.Add(refused);
            new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
            await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync(Token));
        }

        database.Entry(refused).State = EntityState.Detached;
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Note of the failure" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));

        await AssertEmptyAsync(connection);
    }

    // EF keeps the wrapper current after the connection closes. Without its own savepoints, EF would
    // open the connection again and save outside any transaction.
    [Fact]
    public async Task StagedAudit_AfterItsConnectionClosed_IsRejectedOnSave()
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        database.Database.AutoSavepointsEnabled = false;
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Audited" });
        new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
        await database.Database.GetDbConnection().CloseAsync();

        Assert.Same(transaction, database.Database.CurrentTransaction);
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));

        await AssertEmptyAsync(connection);
    }

    // The guard doesn't detect that a rollback, or EF's disposal without commit, removed the saved
    // audit; recovery stays the caller's, with a fresh context.
    [Theory]
    [InlineData("rollback")]
    [InlineData("dispose")]
    public async Task SavedAudit_AfterARollback_IsNotRewrittenOrRejectedByALaterSave(string ending)
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using (var original = await database.Database.BeginTransactionAsync(Token))
        {
            new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
            await database.SaveChangesAsync(Token);
            if (ending == "rollback")
                await original.RollbackAsync(Token);
        }

        Assert.Null(database.Database.CurrentTransaction);
        await using var next = await database.Database.BeginTransactionAsync(Token);
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Later" });
        Assert.Equal(1, await database.SaveChangesAsync(Token));
        await next.CommitAsync(Token);

        Assert.Equal(
            EntityState.Unchanged,
            database.ChangeTracker.Entries<AuditRecord>().Single().State
        );
        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Empty(await read.Set<AuditRecord>().ToArrayAsync(Token));
    }

    // EF keeps the wrapper current while the native transaction ends underneath it.
    [Theory]
    [InlineData("close")]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    public async Task NativelyEndedTransaction_StillCurrentInEf_IsRejectedOnStaging(string ending)
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var audit = new EfAudit<AuditDatabase>(database);
        var native = transaction.GetDbTransaction();
        switch (ending)
        {
            case "close":
                await database.Database.GetDbConnection().CloseAsync();
                break;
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

        Assert.Same(transaction, database.Database.CurrentTransaction);
        Assert.Throws<InvalidOperationException>(() => audit.Stage(AuditConsumer.Entry()));
        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("delete")]
    public async Task QueriedAudit_EditedOrDeleted_IsRejectedOnSave(string mutation)
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await using (var seed = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await seed.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(seed).Stage(AuditConsumer.Entry(id));
            await seed.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var database = AuditDatabase.Open(provider, connection);
        await using var attempt = await database.Database.BeginTransactionAsync(Token);
        var row = await database.Set<AuditRecord>().SingleAsync(Token);
        if (mutation == "edit")
            database.Entry(row).Property(item => item.Outcome).CurrentValue = "changed";
        else
            database.Remove(row);

        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
        await attempt.RollbackAsync(Token);
        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Equal("accepted", (await read.Set<AuditRecord>().SingleAsync(Token)).Outcome);
    }

    private async Task<string> SetupAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = AuditDatabase.Open(provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    private async Task AssertEmptyAsync(string connection)
    {
        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Empty(await read.Set<AuditRecord>().ToArrayAsync(Token));
        Assert.Empty(await read.Set<BusinessRow>().ToArrayAsync(Token));
    }

    private sealed class RetryOnceStrategy(DbContext database)
        : ExecutionStrategy(database, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }
}
