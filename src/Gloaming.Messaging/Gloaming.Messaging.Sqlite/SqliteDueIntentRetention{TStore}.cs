using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite retention of one due-intent table.</summary>
/// <remarks>
/// Calls <see cref="SqliteDueIntentRetention.DeleteClosedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqliteDueIntentServiceCollectionExtensions.AddSqliteDueIntentRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqliteDueIntentRetention<TStore> : IDueIntentRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one due-intent table without opening a connection.</summary>
    /// <param name="table">The due-intent table.</param>
    public SqliteDueIntentRetention(StorageTable table)
    {
        // Quoting checks the names.
        SqliteSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<int> DeleteClosedBatchAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset closedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    ) =>
        SqliteDueIntentRetention.DeleteClosedBatchAsync(
            transaction,
            _table,
            scopeKey,
            closedBefore,
            batchSize,
            cancellationToken
        );
}
