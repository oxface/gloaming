using System.Data.Common;
using Gloaming.StorageVerification;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.StorageCompositionTests;

// One module registers storage of two families that know nothing of each other, and the one call
// verifies both. What a verification finds in one family's tables is proved in that family's suites.
public abstract class RegisteredStorageBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The outbox table sales_outbox and the receipt table sales_receipts are in this schema.
    protected abstract string Schema { get; }

    protected abstract string CreateOutboxSql { get; }

    protected abstract string CreateReceiptsSql { get; }

    // An open connection to a database of its own.
    protected abstract Task<DbConnection> OpenAsync();

    // The outbox and the receipts, both under the one store key.
    protected abstract void Register<TStore>(IServiceCollection services);

    [Fact]
    public async Task OutboxAndReceipts_RegisteredUnderOneStoreKey_AreVerifiedByTheOneCall()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, CreateOutboxSql);
        await ExecuteAsync(connection, CreateReceiptsSql);
        await using var services = Provider();

        Assert.Equal(
            [
                $"command-receipt table {Schema}.sales_receipts",
                $"outbox table {Schema}.sales_outbox",
            ],
            await services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );
    }

    [Fact]
    public async Task OutboxAndReceipts_EachWithADifference_FailTheOneCallInOneException()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(
            connection,
            CreateOutboxSql.Replace("trace_state", "old_state", StringComparison.Ordinal)
        );
        await ExecuteAsync(
            connection,
            CreateReceiptsSql.Replace("operation_id", "old_id", StringComparison.Ordinal)
        );
        await using var services = Provider();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );

        Assert.Contains(
            $"outbox table {Schema}.sales_outbox: column trace_state ",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            $"command-receipt table {Schema}.sales_receipts: column operation_id ",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    private ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        Register<Sales>(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class Sales;
}
