using System.Data.Common;
using Gloaming.EntityFrameworkCore;
using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.EventReactions.ReactionEvents;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.Sqlite.Tests;

// Native EF save integration. The package runs no SQL, so one database is enough. Wholesale adds
// the consumer composition with CommandReceipts and Tenancy ownership validation.
public sealed class SaveTests(SqliteFixture sqlite) : SaveProof(sqlite)
{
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
        await using var operation = new Scenario(Provider, connection);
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
        await using var observer = new Scenario(Provider, connection);
        Assert.Null(await observer.ReadAsync(First, Token));
        Assert.Equal(new AllowanceState(0, 3, 0, 0), await observer.StateAsync(Token));
    }

    [Fact]
    public async Task CallerTransaction_AfterASaveWithReactions_IsNotCommitted()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(Provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        Assert.Same(transaction, operation.Context.Database.CurrentTransaction);
        await AssertStateAsync(connection, false, 0, 1, 0);
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task PendingEvents_SavedWithoutACallerTransaction_AreRejectedBeforeAnyReactionAndNothingIsStored()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(Provider, connection);
        await operation.SubmitAsync(First, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Context.SaveChangesAsync(Token)
        );
        // No reaction ran: nothing loaded the allowance to reserve it, and nothing added a receipt.
        Assert.Empty(operation.Context.Allowances.Local);
        Assert.Empty(operation.Context.Receipts.Local);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task AsyncOnlyReaction_OnSyncSave_IsRejected()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(Provider, connection, asyncOnly: true);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        Assert.Throws<InvalidOperationException>(() => operation.Context.SaveChanges());
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    [Fact]
    public async Task AsyncOnlyReaction_OnAsyncSave_IsAccepted()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(Provider, connection, asyncOnly: true);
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
        await using var operation = new Scenario(Provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        operation.Context.ChangeTracker.DetectChanges();
        operation.AcceptAllChanges();
        await operation.Context.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        // Native acceptance discards the producer edit; its raised event is still dispatched.
        await AssertStateAsync(connection, false, 40, 2, 1);
    }

    [Fact]
    public async Task EmptySave_AcceptedByTheCaller_LetsALaterSaveHandleItsEvents()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(Provider, connection);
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
            Provider.RejectInsertsSql("direct_orders", "receipts", "reject_receipt")
        );
        await using var operation = new Scenario(Provider, connection);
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
        await using var operation = new Scenario(Provider, connection, interceptors: [probe]);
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

    // The dispatcher lets the reaction's exception out as it is. The save is what translates it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reaction_WhoseQueryReportsTheCancellationItsOwnWay_EndsTheSaveWithTheCallersCancellation(
        bool statement
    )
    {
        string connection = await SetupAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Exception failure = statement
            ? new CancelledStatement()
            : new OperationCanceledException(new CancellationToken(canceled: true));
        await using var operation = new Scenario(
            Provider,
            connection,
            interceptors: [new CancelReactionQuery(caller, failure)]
        );
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            operation.Context.SaveChangesAsync(caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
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
            Provider,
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
    public async Task Cascade_OverTheInvocationLimit_IsRejectedAndRollsBackWithTheCallerTransaction()
    {
        string connection = await SetupAsync();
        await using var operation = new Scenario(Provider, connection, maxReactionInvocations: 2);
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
        var probe = new LateEvent();
        await using var operation = new Scenario(Provider, connection, interceptors: [probe]);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        Assert.True(probe.Invoked);
        Assert.Equal(1, operation.PendingCount);
        await transaction.RollbackAsync(CancellationToken.None);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    private async Task SubmitAndCommitAsync(string connection)
    {
        await using var operation = new Scenario(Provider, connection);
        await using var transaction = await operation.Context.Database.BeginTransactionAsync(Token);
        await operation.SubmitAsync(First, Token);
        await operation.Context.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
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
        await using var database = Provider.Connect(connection);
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

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    private sealed class CancelReactionQuery(CancellationTokenSource caller, Exception failure)
        : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (!command.CommandText.Contains("allowances", StringComparison.Ordinal))
                return result;

            await caller.CancelAsync();
            throw failure;
        }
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

    private sealed class LateEvent : SaveChangesInterceptor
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

    [Theory]
    [InlineData("pool", false)]
    [InlineData("pool", true)]
    [InlineData("singleton-factory", false)]
    [InlineData("pooled-factory", false)]
    [InlineData("scoped-factory", false)]
    public async Task PendingEvents_SavedOnAnotherContextThanTheReactionsReceive_AreRejectedAndNothingIsStored(
        string host,
        bool synchronous
    )
    {
        string connection = await SetupAsync();
        await using var provider = BuildHost(host, connection);
        await using var scope = provider.CreateAsyncScope();
        await using var context = CreateContext(host, scope.ServiceProvider);
        (await context.Orders.SingleAsync(row => row.Id == First, Token)).Submit();

        var error = await TrySaveAsync(context, synchronous);

        Assert.IsType<InvalidOperationException>(error);
        await AssertStateAsync(connection, false, 0, 1, 0);
    }

    // The save sees the root's events, never a request scope's, so it can't tell an operation with
    // events from one without.
    [Theory]
    [InlineData("pool", false)]
    [InlineData("pool", true)]
    [InlineData("singleton-factory", false)]
    [InlineData("singleton-factory", true)]
    [InlineData("pooled-factory", false)]
    [InlineData("pooled-factory", true)]
    public async Task Save_UnderAPoolOrSingletonFactoryWithNoEventInItsView_IsRejectedAndNothingIsStored(
        string host,
        bool raisedInTheRequestScope
    )
    {
        string connection = await SetupAsync();
        await using var provider = BuildHost(host, connection);
        await using var scope = provider.CreateAsyncScope();
        await using var context = CreateContext(host, scope.ServiceProvider);
        var draft = AddDraft(context);
        if (raisedInTheRequestScope)
            RaiseInSink(scope.ServiceProvider);

        var error = await TrySaveAsync(context);

        Assert.IsType<InvalidOperationException>(error);
        await AssertStateAsync(connection, false, 0, 1, 0);
        await using var observer = new Scenario(Provider, connection);
        Assert.Null(await observer.ReadAsync(draft, Token));
    }

    [Fact]
    public async Task Save_WithoutPendingEventsOnACreatedContextOfAScopedFactory_IsAccepted()
    {
        string connection = await SetupAsync();
        await using var provider = BuildHost("scoped-factory", connection);
        await using var scope = provider.CreateAsyncScope();
        await using var context = CreateContext("scoped-factory", scope.ServiceProvider);
        var draft = AddDraft(context);

        Assert.Null(await TrySaveAsync(context));

        await using var observer = new Scenario(Provider, connection);
        Assert.NotNull(await observer.ReadAsync(draft, Token));
    }

    [Fact]
    public async Task SinkEvent_RefusedOnACreatedContextOfAScopedFactory_IsHandledByTheScopedContextsSave()
    {
        string connection = await SetupAsync();
        await using var provider = BuildHost("scoped-factory", connection);
        await using var scope = provider.CreateAsyncScope();
        await using var created = CreateContext("scoped-factory", scope.ServiceProvider);
        RaiseInSink(scope.ServiceProvider);
        Assert.IsType<InvalidOperationException>(await TrySaveAsync(created));
        var scoped = scope.ServiceProvider.GetRequiredService<DirectOrdersContext>();

        Assert.Null(await TrySaveAsync(scoped));

        await using var observer = new Scenario(Provider, connection);
        Assert.Equal(1, await observer.Context.Receipts.CountAsync(Token));
    }

    // Under a pool every scope shares the root's dispatcher.
    [Fact]
    public async Task RootContextsSave_AfterARefusedSaveUnderAPool_HandlesItsEvents()
    {
        string connection = await SetupAsync();
        await using var provider = BuildHost("pool", connection);
        await using (var scope = provider.CreateAsyncScope())
        {
            var leased = scope.ServiceProvider.GetRequiredService<DirectOrdersContext>();
            (await leased.Orders.SingleAsync(row => row.Id == First, Token)).Submit();
            Assert.IsType<InvalidOperationException>(await TrySaveAsync(leased));
        }

        var context = provider.GetRequiredService<DirectOrdersContext>();
        (await context.Orders.SingleAsync(row => row.Id == First, Token)).Submit();

        Assert.Null(await TrySaveAsync(context));

        await using var observer = new Scenario(Provider, connection);
        Assert.Equal(1, await observer.Context.Receipts.CountAsync(Token));
    }

    [Theory]
    [InlineData("add-db-context", true)]
    [InlineData("scoped-factory", false)]
    public async Task PendingEvents_SavedOnTheContextTheReactionsReceive_AreHandled(
        string host,
        bool fromTheRoot
    )
    {
        string connection = await SetupAsync();
        await using var provider = BuildHost(host, connection);
        await using var scope = provider.CreateAsyncScope();
        var operation = fromTheRoot ? provider : scope.ServiceProvider;
        var context = operation.GetRequiredService<DirectOrdersContext>();
        (await context.Orders.SingleAsync(row => row.Id == First, Token)).Submit();

        Assert.Null(await TrySaveAsync(context));

        await using var observer = new Scenario(Provider, connection);
        Assert.Equal(1, await observer.Context.Receipts.CountAsync(Token));
    }

    [Fact]
    public async Task Save_OnAHandBuiltContextWhoseTypeIsNotRegistered_IsAccepted()
    {
        string connection = await SetupAsync();
        await using var provider = BuildHost("no-context", connection);
        await using var context = BuildByHand(connection, provider);
        var draft = AddDraft(context);

        Assert.Null(await TrySaveAsync(context));

        await using var observer = new Scenario(Provider, connection);
        Assert.NotNull(await observer.ReadAsync(draft, Token));
    }

    [Fact]
    public async Task Save_OnAHandBuiltContextGivenTheRootProvider_IsRejectedAndNothingIsStored()
    {
        string connection = await SetupAsync();
        await using var provider = BuildHost("add-db-context", connection);
        await using var context = BuildByHand(connection, provider);
        var draft = AddDraft(context);

        var error = await TrySaveAsync(context);

        Assert.IsType<InvalidOperationException>(error);
        await using var observer = new Scenario(Provider, connection);
        Assert.Null(await observer.ReadAsync(draft, Token));
    }

    // Scope validation is off, as a .NET host has it outside Development.
    private ServiceProvider BuildHost(string host, string connection)
    {
        var services = new ServiceCollection();
        services.AddEventReactions<DirectOrdersContext, DirectOrdersModule>(events =>
            events
                .CollectFrom<DirectOrder>(order => order.Events)
                .AddReaction<OrderSubmitted, RecordOrderReceipt>()
        );
        void Use(DbContextOptionsBuilder options) => Provider.Use(options, connection);
        switch (host)
        {
            case "no-context":
                break;
            case "add-db-context":
                services.AddDbContext<DirectOrdersContext>(Use);
                break;
            case "pool":
                services.AddDbContextPool<DirectOrdersContext>(Use);
                break;
            case "singleton-factory":
                services.AddDbContextFactory<DirectOrdersContext>(Use);
                break;
            case "pooled-factory":
                services.AddPooledDbContextFactory<DirectOrdersContext>(Use);
                break;
            default:
                services.AddDbContextFactory<DirectOrdersContext>(Use, ServiceLifetime.Scoped);
                break;
        }

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    // The context an operation saves under each host: the pool's lease, or one the factory creates.
    private static DirectOrdersContext CreateContext(string host, IServiceProvider operation) =>
        host == "pool"
            ? operation.GetRequiredService<DirectOrdersContext>()
            : operation
                .GetRequiredService<IDbContextFactory<DirectOrdersContext>>()
                .CreateDbContext();

    private DirectOrdersContext BuildByHand(string connection, IServiceProvider provider)
    {
        var options = new DbContextOptionsBuilder<DirectOrdersContext>();
        Provider.Use(options, connection);
        options.UseGloamingSaveCoordinator(provider);
        return new(options.Options);
    }

    private static Guid AddDraft(DirectOrdersContext context)
    {
        var id = Guid.NewGuid();
        context.Orders.Add(DirectOrder.Draft(context.Owner, id, 10));
        return id;
    }

    private static void RaiseInSink(IServiceProvider operation) =>
        operation
            .GetRequiredService<IEventSink<DirectOrdersModule>>()
            .Raise(new OrderSubmitted(First, 40));

    // Commits either way, so the database shows what the save wrote, refused or not.
    private static async Task<Exception?> TrySaveAsync(
        DirectOrdersContext context,
        bool synchronous = false
    )
    {
        await using var transaction = await context.Database.BeginTransactionAsync(Token);
        var error = synchronous
            ? Record.Exception(() => context.SaveChanges())
            : await Record.ExceptionAsync(() => context.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);
        return error;
    }
}
