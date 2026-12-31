using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite backlog reads of one inbox table.</summary>
/// <remarks>
/// Calls <see cref="SqliteInboxDiagnostics.ReadBacklogAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqliteInboxServiceCollectionExtensions.AddSqliteInboxBacklog{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqliteInboxBacklog<TStore> : IInboxBacklog<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table.</param>
    public SqliteInboxBacklog(StorageTable table)
    {
        // Quoting checks the names.
        SqliteSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<InboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken = default
    ) => SqliteInboxDiagnostics.ReadBacklogAsync(transaction, _table, cancellationToken);
}
