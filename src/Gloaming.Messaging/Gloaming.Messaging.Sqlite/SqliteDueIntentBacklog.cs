using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite backlog reads of one due-intent table.</summary>
/// <remarks>
/// Calls <see cref="SqliteDueIntentDiagnostics.ReadBacklogAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqliteDueIntentServiceCollectionExtensions.AddSqliteDueIntentBacklog{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqliteDueIntentBacklog<TStore> : IDueIntentBacklog<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one due-intent table without opening a connection.</summary>
    /// <param name="table">The due-intent table.</param>
    public SqliteDueIntentBacklog(StorageTable table)
    {
        // Quoting checks the names.
        SqliteSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<DueIntentBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken = default
    ) => SqliteDueIntentDiagnostics.ReadBacklogAsync(transaction, _table, cancellationToken);
}
