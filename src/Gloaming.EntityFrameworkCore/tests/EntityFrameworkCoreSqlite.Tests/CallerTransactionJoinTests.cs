using System.Data.Common;
using System.Transactions;
using Gloaming.EntityFrameworkCore.Behaviour;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.Sqlite.Tests;

// A context that already exists joins a transaction of another; the stores' tests cover the
// contexts that a factory creates.
public sealed class CallerTransactionJoinTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinedContext_SavedInTheTransaction_EndsWithIt(bool commit)
    {
        string connection = await ProbeDatabase.CreateAsync(_provider, Token);
        await using var caller = ProbeDatabase.Plain(_provider, connection);
        await using var transaction = await caller.Database.BeginTransactionAsync(Token);
        await using var joined = ProbeDatabase.Plain(_provider, connection);

        await CallerTransaction.JoinAsync(joined, transaction.GetDbTransaction(), Token);
        joined.Add(new ProbeRow { Id = Guid.NewGuid(), Name = "joined" });
        await joined.SaveChangesAsync(Token);
        if (commit)
            await transaction.CommitAsync(Token);
        else
            await transaction.RollbackAsync(Token);

        string[] expected = commit ? ["joined"] : [];
        Assert.Equal(expected, await ProbeDatabase.NamesAsync(_provider, connection, Token));
    }

    // EF refuses it as well, but only once the context is on the transaction's connection.
    [Fact]
    public async Task Transaction_BesideAnAmbientOne_IsRefusedAndLeavesTheContext()
    {
        string connection = await ProbeDatabase.CreateAsync(_provider, Token);
        await using var caller = ProbeDatabase.Plain(_provider, connection);
        await using var transaction = await caller.Database.BeginTransactionAsync(Token);
        await using var joined = ProbeDatabase.Plain(_provider, connection);
        var own = joined.Database.GetDbConnection();
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallerTransaction.JoinAsync(joined, transaction.GetDbTransaction(), Token)
        );

        Assert.Same(own, joined.Database.GetDbConnection());
    }

    [Fact]
    public async Task PooledContext_AskedToJoin_IsRefusedAndKeepsItsConnection()
    {
        string connection = await ProbeDatabase.CreateAsync(_provider, Token);
        await using var caller = ProbeDatabase.Plain(_provider, connection);
        await using var transaction = await caller.Database.BeginTransactionAsync(Token);
        var pool = new PooledDbContextFactory<ProbeDatabase>(
            _provider.Use(new DbContextOptionsBuilder<ProbeDatabase>(), connection).Options
        );
        await using var pooled = await pool.CreateDbContextAsync(Token);
        var own = pooled.Database.GetDbConnection();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallerTransaction.JoinAsync(pooled, transaction.GetDbTransaction(), Token)
        );

        Assert.Same(own, pooled.Database.GetDbConnection());
    }

    [Fact]
    public async Task PooledContext_WithoutATransaction_IsRefused()
    {
        string connection = await ProbeDatabase.CreateAsync(_provider, Token);
        var pool = new PooledDbContextFactory<ProbeDatabase>(
            _provider.Use(new DbContextOptionsBuilder<ProbeDatabase>(), connection).Options
        );
        await using var pooled = await pool.CreateDbContextAsync(Token);
        await using var unpooled = ProbeDatabase.Plain(_provider, connection);

        Assert.Throws<InvalidOperationException>(() => CallerTransaction.RequireUnpooled(pooled));
        CallerTransaction.RequireUnpooled(unpooled);
    }

    [Fact]
    public async Task ContextWithAnOpenConnectionOfItsOwn_AskedToJoin_IsRefusedAndKeepsIt()
    {
        string connection = await ProbeDatabase.CreateAsync(_provider, Token);
        await using var caller = ProbeDatabase.Plain(_provider, connection);
        await using var transaction = await caller.Database.BeginTransactionAsync(Token);
        await using var joined = ProbeDatabase.Plain(_provider, connection);
        var own = joined.Database.GetDbConnection();
        await own.OpenAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CallerTransaction.JoinAsync(joined, transaction.GetDbTransaction(), Token)
        );

        Assert.Same(own, joined.Database.GetDbConnection());
    }

    [Fact]
    public async Task ContextOnTheTransactionsOpenConnection_AskedToJoin_Joins()
    {
        string connection = await ProbeDatabase.CreateAsync(_provider, Token);
        await using var caller = ProbeDatabase.Plain(_provider, connection);
        await using var transaction = await caller.Database.BeginTransactionAsync(Token);
        await using var joined = new ProbeDatabase(
            new DbContextOptionsBuilder<ProbeDatabase>()
                .UseSqlite(caller.Database.GetDbConnection())
                .Options
        );

        await CallerTransaction.JoinAsync(joined, transaction.GetDbTransaction(), Token);

        Assert.NotNull(CallerTransaction.FindOpen(joined));
    }

    // An interceptor that asks the server, as row security's does, can report the cancelled
    // statement as a failure of the database.
    [Fact]
    public async Task Join_CancelledInAnInterceptor_ThrowsTheCallersCancellation()
    {
        string connection = await ProbeDatabase.CreateAsync(_provider, Token);
        await using var caller = ProbeDatabase.Plain(_provider, connection);
        await using var transaction = await caller.Database.BeginTransactionAsync(Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var joined = new ProbeDatabase(
            _provider
                .Use(new DbContextOptionsBuilder<ProbeDatabase>(), connection)
                .AddInterceptors(new CancelledUse(cancellation))
                .Options
        );

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            CallerTransaction.JoinAsync(joined, transaction.GetDbTransaction(), cancellation.Token)
        );

        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        Assert.IsType<SqliteException>(cancelled.InnerException);
    }

    private sealed class CancelledUse(CancellationTokenSource caller) : DbTransactionInterceptor
    {
        public override async ValueTask<DbTransaction> TransactionUsedAsync(
            DbConnection connection,
            TransactionEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            await caller.CancelAsync();
            throw new SqliteException("interrupted", 9);
        }
    }
}
