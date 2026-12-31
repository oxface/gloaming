using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server retention of one outbox table.</summary>
/// <remarks>
/// Calls <see cref="SqlServerOutboxRetention.DeleteDispatchedBatchAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxRetention{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqlServerOutboxRetention<TStore> : IOutboxRetention<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public SqlServerOutboxRetention(StorageTable table)
    {
        // Quoting checks the names.
        SqlServerSql.Quote(table);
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
        SqlServerOutboxRetention.DeleteDispatchedBatchAsync(
            transaction,
            _table,
            routeKey,
            dispatchedBefore,
            batchSize,
            cancellationToken
        );
}
