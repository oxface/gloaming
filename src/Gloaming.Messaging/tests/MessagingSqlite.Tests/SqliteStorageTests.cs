using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The storage behaviour suite on SQLite through plain Microsoft.Data.Sqlite, as a consumer without
// EF (or with Dapper, which adds only extension methods on the same connection) calls it: the
// caller opens each connection, begins and ends each transaction and creates the tables from the
// package's DDL. Nothing is registered and no DbContext exists. Caller transactions begin
// deferred, the hardest case: each operation must take the write lock itself.
public sealed class SqliteStorageTests : StorageBehaviour<SqliteStorageTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    [Fact]
    public void SqliteStorageAndItsPlainConsumer_ByAssemblyReferences_UseNoEntityFrameworkCore()
    {
        static bool IsEf(System.Reflection.AssemblyName name) =>
            name.Name!.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal);

        Assert.DoesNotContain(typeof(SqliteOutbox<>).Assembly.GetReferencedAssemblies(), name =>
            IsEf(name)
        );
    }

    // Microsoft.Data.Sqlite does not learn of a COMMIT sent as SQL text, so the completion commits
    // on its own before the step finds its savepoint gone: the delivery does not stay pending.
    [Fact]
    public async Task ProcessingStep_HandlerCommitsWithSqlText_FailsWithTheDeliveryProcessed()
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        var handler = new InvoiceHandler<Billing>(harness)
        {
            AfterWrite = (delivery, token) => ExecuteAsync(delivery.Transaction, "COMMIT", token),
        };

        await using (var transaction = await harness.BeginAsync())
        {
            await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor()
                    .ProcessNextAsync(transaction.Transaction, Subscription, handler, Token)
            );

            // The driver still holds the committed transaction and throws when it cannot roll it
            // back on disposal, so give it one to end.
            await ExecuteAsync(transaction.Transaction, "BEGIN", Token);
        }

        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "processed_at IS NOT NULL AND failure_count = 0"
            )
        );
    }

    protected override async Task<StorageHarness<Billing>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<Billing>(deferred: true);

    private static async Task ExecuteAsync(
        DbTransaction transaction,
        string sql,
        CancellationToken token
    )
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
    }
}

// The same suite with the driver's default BeginTransaction, which is IMMEDIATE: the caller holds
// the write lock from BEGIN, as an EF caller does.
public sealed class SqliteImmediateStorageTests
    : StorageBehaviour<SqliteImmediateStorageTests.Billing>
{
    public sealed class Billing;

    protected override async Task<StorageHarness<Billing>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<Billing>(deferred: false);
}

internal static class SqliteCaller
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static async Task<StorageHarness<TStore>> CreateAsync<TStore>(bool deferred)
    {
        string connection = SqliteBilling.NewDatabase();
        var reads = new SqliteConnection(connection);
        await reads.OpenAsync(Token);
        await using (var command = reads.CreateCommand())
        {
            command.CommandText = SqliteBilling.Ddl;
            await command.ExecuteNonQueryAsync(Token);
        }

        return new Harness<TStore>(connection, reads, deferred);
    }

    // For the calls that must be refused before they reach a database: no file is created.
    internal static StorageHarness<TStore> Unopened<TStore>() =>
        new Harness<TStore>(SqliteBilling.NewDatabase(), new SqliteConnection(), deferred: true);

    private sealed class Harness<TStore>(string connection, SqliteConnection reads, bool deferred)
        : SqliteBilling.Harness<TStore>(connection, reads)
    {
        private readonly List<SqliteConnection> opened = [reads];

        public override async Task<StorageTransaction> BeginAsync()
        {
            var session = await OpenAsync();
            return new CallerTransaction(session.BeginTransaction(deferred));
        }

        public override async Task<DbConnection> DispatchConnectionAsync() => await OpenAsync();

        public override async ValueTask DisposeAsync()
        {
            foreach (var each in opened)
                await each.DisposeAsync();
            SqliteBilling.DeleteDatabase(Connection);
        }

        private async Task<SqliteConnection> OpenAsync()
        {
            var session = new SqliteConnection(Connection);
            opened.Add(session);
            await session.OpenAsync(Token);
            return session;
        }
    }

    private sealed class CallerTransaction(SqliteTransaction transaction) : StorageTransaction
    {
        public override DbTransaction Transaction => transaction;

        public override Task CommitAsync() => transaction.CommitAsync(Token);

        public override Task RollbackAsync() => transaction.RollbackAsync(Token);

        public override ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
