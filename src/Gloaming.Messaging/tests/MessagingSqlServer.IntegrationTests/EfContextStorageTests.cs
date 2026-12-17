using System.Data;
using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The storage behaviour suite on SQL Server through an EF context: each transaction is begun and
// ended through EF and the storage writes on its native transaction, and dispatch opens the
// context's closed connection through the EF adapter. It runs with READ_COMMITTED_SNAPSHOT on
// and, below, with it off.
public class EfContextStorageTests(SqlServerFixture sqlServer)
    : StorageBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected virtual bool ReadCommittedSnapshot => true;

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync()
    {
        var (connection, reads) = await SqlServerBilling.CreateAsync(
            sqlServer,
            ReadCommittedSnapshot,
            Token
        );
        return new Harness(connection, reads);
    }

    private sealed class Harness(string connection, SqlConnection reads)
        : SqlServerBilling.Harness<BillingContext>
    {
        private readonly List<BillingContext> contexts = [];

        public override DbConnection Reads => reads;

        public override async Task<StorageTransaction> BeginAsync()
        {
            var context = Context();
            return new ContextTransaction(
                await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, Token)
            );
        }

        public override Task<DbConnection> DispatchConnectionAsync() =>
            Context().OpenDispatchConnectionAsync(Token);

        public override async ValueTask DisposeAsync()
        {
            foreach (var context in contexts)
                await context.DisposeAsync();
            await reads.DisposeAsync();
        }

        private BillingContext Context()
        {
            var context = new BillingContext(
                new DbContextOptionsBuilder<BillingContext>().UseSqlServer(connection).Options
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

public sealed class EfContextLockingReadStorageTests(SqlServerFixture sqlServer)
    : EfContextStorageTests(sqlServer)
{
    protected override bool ReadCommittedSnapshot => false;
}
