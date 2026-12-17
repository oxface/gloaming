using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The storage behaviour suite on SQL Server through plain SqlClient, as a consumer without EF (or
// with Dapper, which adds only extension methods on the same connection) calls it: the caller
// opens each connection, begins and ends each transaction and creates the tables from the
// package's DDL. Nothing is registered and no DbContext exists. It runs with
// READ_COMMITTED_SNAPSHOT on and, below, with it off.
public class SqlClientStorageTests(SqlServerFixture sqlServer)
    : StorageBehaviour<SqlClientStorageTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected virtual bool ReadCommittedSnapshot => true;

    [Fact]
    public void TheStorageReferencesNoEntityFrameworkCoreOrDriver()
    {
        Assert.DoesNotContain(typeof(SqlServerOutbox<>).Assembly.GetReferencedAssemblies(), name =>
            name.Name!.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
            || name.Name.StartsWith("Microsoft.Data.SqlClient", StringComparison.Ordinal)
        );
    }

    protected override async Task<StorageHarness<Billing>> HarnessAsync()
    {
        var (connection, reads) = await SqlServerBilling.CreateAsync(
            sqlServer,
            ReadCommittedSnapshot,
            Token
        );
        return new Harness(connection, reads);
    }

    private sealed class Harness(string connection, SqlConnection reads)
        : SqlServerBilling.Harness<Billing>
    {
        private readonly List<SqlConnection> opened = [reads];

        public override DbConnection Reads => reads;

        public override async Task<StorageTransaction> BeginAsync()
        {
            var session = await OpenAsync();
            return new CallerTransaction(
                (SqlTransaction)
                    await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, Token)
            );
        }

        public override async Task<DbConnection> DispatchConnectionAsync() => await OpenAsync();

        public override async ValueTask DisposeAsync()
        {
            foreach (var each in opened)
                await each.DisposeAsync();
        }

        private async Task<SqlConnection> OpenAsync()
        {
            var session = new SqlConnection(connection);
            opened.Add(session);
            await session.OpenAsync(Token);
            return session;
        }
    }

    private sealed class CallerTransaction(SqlTransaction transaction) : StorageTransaction
    {
        public override DbTransaction Transaction => transaction;

        public override Task CommitAsync() => transaction.CommitAsync(Token);

        public override Task RollbackAsync() => transaction.RollbackAsync(Token);

        public override ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}

// SQL Server's default for a new database: ReadCommitted reads take shared locks and wait for
// other transactions' uncommitted writes instead of reading the last committed version.
public sealed class SqlClientLockingReadStorageTests(SqlServerFixture sqlServer)
    : SqlClientStorageTests(sqlServer)
{
    protected override bool ReadCommittedSnapshot => false;
}
