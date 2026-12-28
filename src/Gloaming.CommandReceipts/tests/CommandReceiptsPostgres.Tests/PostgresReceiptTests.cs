using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.CommandReceipts.Postgres.Tests;

// What only the PostgreSQL store does: the advisory-lock frame and the transaction that PostgreSQL
// aborts under a cancelled waiter; and an EF caller passing the context's transaction.
public sealed class PostgresReceiptTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task V1LockValue_HeldByAnotherTransaction_BlocksAcquireUntilCommit()
    {
        var harness = new PostgresHarness(postgres);
        await harness.CreateDatabaseAsync(Token);
        var store = new PostgresCommandReceipts("deployment", "logical_actions");
        await using var holder = new NpgsqlConnection(harness.ConnectionString);
        await holder.OpenAsync(Token);
        await using (var schema = new NpgsqlCommand("CREATE SCHEMA deployment", holder))
            await schema.ExecuteNonQueryAsync(Token);
        await using (var table = new NpgsqlCommand(store.CreateTableSql(), holder))
            await table.ExecuteNonQueryAsync(Token);

        await using var held = await holder.BeginTransactionAsync(Token);
        // The current V1 frame from the package README, calculated independently of the library:
        // deployment, logical_actions, admitted-tenant, publish and the ID below.
        await using (
            var command = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(-2187035804754743166::bigint)",
                holder,
                held
            )
        )
            await command.ExecuteNonQueryAsync(Token);

        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var acquiring = store.AcquireAsync(
            transaction,
            new("admitted-tenant", "publish", Guid.Parse("1d700000-0000-0000-0000-000000000001")),
            "input",
            Token
        );
        var waiting = PostgresHarness.WaitForLockWaiterAsync(harness.ConnectionString, Token);
        Assert.Same(waiting, await Task.WhenAny(acquiring, waiting));
        await waiting;
        await held.CommitAsync(Token);
        Assert.Null(await acquiring);
    }

    // What a waiter that was cancelled receives is shared behaviour. PostgreSQL also aborts its
    // transaction, so the waiter can't retain a result for a key that it never acquired.
    [Fact]
    public async Task Transaction_AfterItsWaitForTheKeysLockWasCancelled_IsAbortedByPostgreSql()
    {
        var harness = new PostgresHarness(postgres);
        await harness.CreateDatabaseAsync(Token);
        var store = PostgresHarness.Store;
        var key = Key();
        await using var holder = await harness.OpenAsync(Token);
        await using var held = await holder.BeginTransactionAsync(Token);
        Assert.Null(await store.AcquireAsync(held, key, "input", Token));
        await using var waiter = await harness.OpenAsync(Token);
        await using var waiting = await waiter.BeginTransactionAsync(Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var acquiring = store.AcquireAsync(waiting, key, "input", cancel.Token);
        await PostgresHarness.WaitForLockWaiterAsync(harness.ConnectionString, Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(acquiring, cancel)
        );

        var aborted = await Assert.ThrowsAsync<PostgresException>(() =>
            store.RetainAsync(waiting, key, "input", new(1, "waiter"), Token)
        );

        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, aborted.SqlState);
    }

    [Fact]
    public async Task Receipt_FromAnEfCaller_CommitsAndRollsBackWithTheSavedChanges()
    {
        var harness = new PostgresHarness(postgres);
        await harness.CreateDatabaseAsync(Token);
        var key = Key();
        foreach (bool commit in new[] { false, true })
        {
            await using var database = new EffectDatabase(harness.ConnectionString);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var native = transaction.GetDbTransaction();
            Assert.Null(await PostgresHarness.Store.AcquireAsync(native, key, "input", Token));
            database.Add(new Effect { Id = Guid.NewGuid().ToString("D") });
            await database.SaveChangesAsync(Token);
            await PostgresHarness.Store.RetainAsync(native, key, "input", new(1, "saved"), Token);
            if (commit)
                await transaction.CommitAsync(Token);
            else
                await transaction.RollbackAsync(Token);
        }

        await using var connection = await harness.OpenAsync(Token);
        await using var replay = await connection.BeginTransactionAsync(Token);
        Assert.Equal(
            new CommandReceiptContent(1, "saved"),
            await PostgresHarness.Store.AcquireAsync(replay, key, "input", Token)
        );
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM effects",
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)replay
        );
        Assert.Equal(1L, await count.ExecuteScalarAsync(Token));
    }

    private static CommandReceiptKey Key() => new("tenant-a", "publish", Guid.NewGuid());

    private sealed class EffectDatabase(string connection) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseNpgsql(connection);

        protected override void OnModelCreating(ModelBuilder model)
        {
            var effect = model.Entity<Effect>().ToTable("effects");
            effect.HasKey(row => row.Id);
            effect.Property(row => row.Id).HasColumnName("id");
        }
    }

    private sealed class Effect
    {
        public string Id { get; set; } = "";
    }
}
