using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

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
        private readonly List<SqliteConnection> _opened = [reads];

        public override async Task<StorageTransaction> BeginAsync()
        {
            var session = await OpenAsync();
            return new CallerTransaction(session.BeginTransaction(deferred));
        }

        public override async Task<DbConnection> DispatchConnectionAsync() => await OpenAsync();

        public override async ValueTask DisposeAsync()
        {
            foreach (var each in _opened)
                await each.DisposeAsync();
            SqliteBilling.DeleteDatabase(Connection);
        }

        private async Task<SqliteConnection> OpenAsync()
        {
            var session = new SqliteConnection(Connection);
            _opened.Add(session);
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
