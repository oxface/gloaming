using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.CommandReceipts.Sqlite;

/// <summary>Optional registration of the SQLite receipt store under a store key.</summary>
/// <remarks>It binds an object that can also be constructed directly, and records its table for
/// <c>VerifyGloamingStorageAsync</c>. It creates no table and runs nothing.</remarks>
public static class SqliteCommandReceiptsServiceCollectionExtensions
{
    /// <summary>Registers the receipt store of one table as a singleton
    /// <see cref="CommandReceiptStore"/> under the key <c>typeof(TStore)</c>.</summary>
    /// <remarks>Inject it with <c>[FromKeyedServices(typeof(TStore))]</c>, naming the type that
    /// <typeparamref name="TStore"/> stands for. The store keeps no state between calls, so every
    /// scope shares one.</remarks>
    /// <typeparam name="TStore">The key naming the module's receipt registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="schema">
    /// The name of the table's database, <c>main</c> or an attached one.
    /// </param>
    /// <param name="table">The table's name.</param>
    /// <param name="maxTextBytes">The most UTF-8 bytes the store accepts of the comparison input
    /// and, separately, of the result payload.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">A name is blank or contains NUL.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTextBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">A receipt store is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddSqliteCommandReceipts<TStore>(
        this IServiceCollection services,
        string schema,
        string table = "command_receipts",
        int maxTextBytes = CommandReceiptStore.DefaultMaxTextBytes
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        var receipts = new SqliteCommandReceipts(schema, table, maxTextBytes);
        if (
            services.Any(item =>
                item.ServiceType == typeof(CommandReceiptStore)
                && Equals(item.ServiceKey, typeof(TStore))
            )
        )
            throw new InvalidOperationException(
                $"{typeof(CommandReceiptStore)} is already registered for '{typeof(TStore)}'; register it once."
            );

        services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            SqliteCommandReceiptsTable.Verification(schema, table)
        );
        services.AddKeyedSingleton<CommandReceiptStore>(typeof(TStore), receipts);
        return services;
    }
}
