using System.Data.Common;
using Gloaming.EventReactions.ReactionFacts;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.EventReactions.TestSupport;

// Native EF save integration. Wholesale adds the consumer composition with CommandReceipts and
// Tenancy ownership validation.
public abstract class SaveTests(TestDatabase provider)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly Guid First = Guid.Parse("d21a0000-0000-0000-0000-000000000011");

    [Theory]
    [InlineData("sync")]
    [InlineData("sync-false")]
    [InlineData("async")]
    [InlineData("async-false")]
    public async Task DeletedRoot_AfterItsSaveIsAccepted_HasReleasedItsAllowanceAndLeftNoEventsPending(
        string save
    )
    {
        string connection = await SetupAsync();
        await SubmitAndCommitAsync(connection);
        await using var operation = new Scenario(provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        object root = await operation.DeleteAsync(First, Token);
        Assert.Equal(EntityState.Deleted, operation.Context.Entry(root).State);
        await SaveAsync(operation.Context, save);
        if (save.EndsWith("false", StringComparison.Ordinal))
        {
            Assert.Equal(EntityState.Deleted, operation.Context.Entry(root).State);
            operation.AcceptAllChanges();
        }

        Assert.Equal(EntityState.Detached, operation.Context.Entry(root).State);
        Assert.Equal(0, operation.PendingCount);
        await transaction.CommitAsync(Token);
        await using var observer = new Scenario(provider, connection);
        Assert.Null(await observer.ReadAsync(First, Token));
        Assert.Equal(new AllowanceState(0, 3, 0, 0), await observer.StateAsync(Token));
    }

    [Fact]
    public async Task CallerTransaction_AfterASaveWithReactions_IsNotCommitted()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        Assert.Same(transaction, operation.Context.Database.CurrentTransaction);
        await AssertStateAsync(connection, false, 0, 1, 0);
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task PendingEvents_SavedWithoutACallerTransaction_AreRejectedBeforeAnyHandlerAndNothingIsStored()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(provider, connection);
        await operation.SubmitAsync(First, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Context.SaveChangesAsync(Token)
        );
        // No handler ran: nothing loaded the allowance to reserve it, and nothing added a receipt.
        Assert.Empty(operation.Context.Allowances.Local);
        Assert.Empty(operation.Context.Receipts.Local);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task AsyncOnlyHandler_OnSyncSave_IsRejected()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(provider, connection, asyncOnly: true);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        Assert.Throws<InvalidOperationException>(() => operation.Context.SaveChanges());
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task AsyncOnlyHandler_OnAsyncSave_IsAccepted()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(provider, connection, asyncOnly: true);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await AssertStateAsync(connection, true, 40, 2, 1);
    }

    [Fact]
    public async Task RaisedEvents_AfterTheirChangesAreAcceptedUnsaved_AreStillDispatched()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        operation.Context.ChangeTracker.DetectChanges();
        operation.AcceptAllChanges();
        await operation.Context.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        // Native acceptance discards the producer edit; its raised fact is still dispatched.
        await AssertStateAsync(connection, false, 40, 2, 1);
    }

    [Fact]
    public async Task EmptySave_AcceptedByTheCaller_LetsALaterSaveHandleItsEvents()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        Assert.Equal(0, await operation.Context.SaveChangesAsync(false, Token));
        operation.AcceptAllChanges();
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await AssertStateAsync(connection, true, 40, 2, 1);
    }

    [Fact]
    public async Task WriteFailure_DuringASyncSave_RollsBackWithTheCallerTransaction()
    {
        string connection = await SetupAsync();
        // The receipt reaction's insert fails in the database during the native save.
        await ExecuteAsync(
            connection,
            provider.RejectInsertsSql("direct_orders", "receipts", "reject_receipt")
        );
        await using var operation = new Scenario(provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        var failure = Assert.Throws<DbUpdateException>(() => operation.Context.SaveChanges());
        Assert.IsAssignableFrom<DbException>(failure.InnerException);
        Assert.Equal(0, operation.PendingCount);
        Assert.Same(transaction, operation.Context.Database.CurrentTransaction);
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task Cancellation_DuringTheDatabaseWrite_RollsBackWithTheCallerTransaction()
    {
        string connection = await SetupAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var probe = new CancelNativeWrite(cancellation);
        await using var operation = new Scenario(provider, connection, interceptors: [probe]);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.Context.SaveChangesAsync(cancellation.Token)
        );
        Assert.True(probe.Invoked);
        Assert.Equal(0, operation.PendingCount);
        Assert.Same(transaction, operation.Context.Database.CurrentTransaction);
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionCallbackFailure_AfterTheWrite_RollsBackWithTheCallerTransaction(
        bool synchronous
    )
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(
            provider,
            connection,
            interceptors: [new RejectCompletion()]
        );
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await Assert.ThrowsAsync<CompletionRejectedException>(() =>
            SaveAsync(operation.Context, synchronous ? "sync" : "async")
        );
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task Cascade_OverTheInvocationCeiling_IsRejectedAndRollsBackWithTheCallerTransaction()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(provider, connection, ceiling: 2);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Context.SaveChangesAsync(Token)
        );
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task Event_RaisedByALaterSavingInterceptor_StaysPending()
    {
        string connection = await SetupAsync();
        var probe = new LateFact();
        await using var operation = new Scenario(provider, connection, interceptors: [probe]);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        Assert.True(probe.Invoked);
        Assert.Equal(1, operation.PendingCount);
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    private async Task<string> SetupAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var setup = new Scenario(provider, connection);
        await setup.Context.Database.EnsureCreatedAsync(Token);
        setup.Seed(First, 40);
        await setup.Context.SaveChangesAsync(Token);
        return connection;
    }

    private async Task SubmitAndCommitAsync(string connection)
    {
        await using var operation = new Scenario(provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private async Task AssertStateAsync(
        string connection,
        bool submitted,
        decimal reserved,
        long version,
        int count
    )
    {
        await using var observer = new Scenario(provider, connection);
        var root = await observer.ReadAsync(First, Token);
        Assert.NotNull(root);
        Assert.Equal(submitted, root.Submitted);
        Assert.Equal(submitted ? 2 : 1, root.Version);
        Assert.Equal(
            new AllowanceState(reserved, version, count, count),
            await observer.StateAsync(Token)
        );
    }

    private static Task SaveAsync(DbContext context, string save)
    {
        if (save == "sync")
            context.SaveChanges();
        else if (save == "sync-false")
            context.SaveChanges(false);
        else if (save == "async")
            return context.SaveChangesAsync(Token);
        else
            return context.SaveChangesAsync(false, Token);

        return Task.CompletedTask;
    }

    private async Task ExecuteAsync(string connection, string sql)
    {
        await using var database = provider.Connect(connection);
        await database.OpenAsync(Token);
        await using var command = database.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class CompletionRejectedException : Exception;

    private sealed class RejectCompletion : SaveChangesInterceptor
    {
        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result) =>
            throw new CompletionRejectedException();

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        ) => throw new CompletionRejectedException();
    }

    private sealed class CancelNativeWrite(CancellationTokenSource cancellation)
        : DbCommandInterceptor
    {
        public bool Invoked { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.Ordinal))
            {
                Invoked = true;
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class LateFact : SaveChangesInterceptor
    {
        public bool Invoked { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Invoked = true;
            ((DirectOrdersContext)eventData.Context!)
                .Orders.Local.Single()
                .Events.Raise(new OrderSubmitted(First, 40));
            return ValueTask.FromResult(result);
        }
    }
}
