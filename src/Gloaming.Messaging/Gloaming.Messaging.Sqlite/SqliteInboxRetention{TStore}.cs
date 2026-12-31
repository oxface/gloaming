using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite retention of one inbox table.</summary>
/// <remarks>
/// Calls <see cref="SqliteInboxRetention.DeleteProcessedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqliteInboxServiceCollectionExtensions.AddSqliteInboxRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqliteInboxRetention<TStore> : IInboxRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table.</param>
    public SqliteInboxRetention(StorageTable table)
    {
        // Quoting checks the names.
        SqliteSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<int> DeleteProcessedBatchAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        DateTimeOffset processedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    ) =>
        SqliteInboxRetention.DeleteProcessedBatchAsync(
            transaction,
            _table,
            subscriptionKey,
            producerKey,
            processedBefore,
            batchSize,
            cancellationToken
        );
}
