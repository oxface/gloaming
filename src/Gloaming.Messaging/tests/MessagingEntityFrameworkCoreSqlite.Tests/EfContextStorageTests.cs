using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// The storage behaviour suite on SQLite through an EF context: each transaction is begun and ended
// through EF, which begins IMMEDIATE, and the storage writes on its native transaction; dispatch
// opens the context's closed connection through the EF adapter. The plain-driver path runs the
// same suite in MessagingSqlite.Tests.
public sealed class EfContextStorageTests : StorageBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync()
    {
        string connection = SqliteBilling.NewDatabase();
        var reads = new SqliteConnection(connection);
        await reads.OpenAsync(Token);
        await using (var command = reads.CreateCommand())
        {
            command.CommandText = SqliteBilling.Ddl;
            await command.ExecuteNonQueryAsync(Token);
        }

        return new Harness(connection, reads);
    }

    private sealed class Harness(string connection, SqliteConnection reads)
        : SqliteBilling.Harness<BillingContext>(connection, reads)
    {
        private readonly List<BillingContext> contexts = [];

        public override async Task<StorageTransaction> BeginAsync() =>
            new ContextTransaction(await Context().Database.BeginTransactionAsync(Token));

        public override Task<DbConnection> DispatchConnectionAsync() =>
            Context().OpenDispatchConnectionAsync(Token);

        public override async ValueTask DisposeAsync()
        {
            foreach (var context in contexts)
                await context.DisposeAsync();
            await reads.DisposeAsync();
            SqliteBilling.DeleteDatabase(Connection);
        }

        private BillingContext Context()
        {
            var context = new BillingContext(
                new DbContextOptionsBuilder<BillingContext>().UseSqlite(Connection).Options
            );
            contexts.Add(context);
            return context;
        }
    }

    private sealed class ContextTransaction(IDbContextTransaction transaction) : StorageTransaction
    {
        public override DbTransaction Transaction => transaction.GetDbTransaction();

        public override Task CommitAsync() => transaction.CommitAsync(Token);

        public override Task RollbackAsync() => transaction.RollbackAsync(Token);

        public override ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
