using System.Data;
using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// The storage harness of a consumer with an EF context: each transaction is begun and ended
// through EF and the storage writes on its native transaction, and dispatch opens the context's
// closed connection through the EF adapter.
internal sealed class EfContextHarness(string connection, NpgsqlConnection reads)
    : PostgresBilling.Harness<EfContextStorageTests.BillingContext>
{
    private readonly List<EfContextStorageTests.BillingContext> contexts = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<EfContextHarness> CreateAsync(PostgreSqlFixture postgres)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        var reads = new NpgsqlConnection(connection);
        await reads.OpenAsync(Token);
        foreach (string ddl in PostgresBilling.Ddl)
        {
            await using var command = new NpgsqlCommand(ddl, reads);
            await command.ExecuteNonQueryAsync(Token);
        }

        return new(connection, reads);
    }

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

    private EfContextStorageTests.BillingContext Context()
    {
        var context = new EfContextStorageTests.BillingContext(
            new DbContextOptionsBuilder<EfContextStorageTests.BillingContext>()
                .UseNpgsql(connection)
                .Options
        );
        contexts.Add(context);
        return context;
    }

    private sealed class ContextTransaction(IDbContextTransaction transaction) : StorageTransaction
    {
        public override DbTransaction Transaction => transaction.GetDbTransaction();

        public override Task CommitAsync() => transaction.CommitAsync(Token);

        public override Task RollbackAsync() => transaction.RollbackAsync(Token);

        public override ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
