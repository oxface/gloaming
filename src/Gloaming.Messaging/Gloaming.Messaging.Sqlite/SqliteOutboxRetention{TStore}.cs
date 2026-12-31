using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite retention of one outbox table.</summary>
/// <remarks>
/// Calls <see cref="SqliteOutboxRetention.DeleteDispatchedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqliteOutboxRetention<TStore> : IOutboxRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table.</param>
    public SqliteOutboxRetention(StorageTable table)
    {
        // Quoting checks the names.
        SqliteSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<int> DeleteDispatchedBatchAsync(
        DbTransaction transaction,
        string routeKey,
        DateTimeOffset dispatchedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    ) =>
        SqliteOutboxRetention.DeleteDispatchedBatchAsync(
            transaction,
            _table,
            routeKey,
            dispatchedBefore,
            batchSize,
            cancellationToken
        );
}
