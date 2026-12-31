using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The storage harness of a consumer that opens its own SqlClient connections and begins and ends
// its own transactions.
public sealed class SqlClientHarness<TStore>(string connection, SqlConnection reads)
    : SqlServerBilling.Harness<TStore>(connection)
{
    private readonly List<SqlConnection> _opened = [reads];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public override DbConnection Reads => reads;

    public override async Task<StorageTransaction> BeginAsync()
    {
        var session = await OpenAsync();
        return new CallerTransaction(
            (SqlTransaction)await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, Token)
        );
    }

    public override async Task<DbConnection> DispatchConnectionAsync() => await OpenAsync();

    public async Task<SqlConnection> OpenAsync(bool multipleActiveResultSets = false)
    {
        var session = new SqlConnection(
            new SqlConnectionStringBuilder(Connection)
            {
                MultipleActiveResultSets = multipleActiveResultSets,
            }.ConnectionString
        );
        _opened.Add(session);
        await session.OpenAsync(Token);
        return session;
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var each in _opened)
            await each.DisposeAsync();
    }

    private sealed class CallerTransaction(SqlTransaction transaction) : StorageTransaction
    {
        public override DbTransaction Transaction => transaction;

        public override Task CommitAsync() => transaction.CommitAsync(Token);

        public override Task RollbackAsync() => transaction.RollbackAsync(Token);

        public override ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
