using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL backlog reads of one due-intent table.</summary>
/// <remarks>
/// Calls <see cref="PostgresDueIntentDiagnostics.ReadBacklogAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="PostgresDueIntentServiceCollectionExtensions.AddPostgresDueIntentBacklog{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class PostgresDueIntentBacklog<TStore> : IDueIntentBacklog<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one due-intent table without opening a connection.</summary>
    /// <param name="table">The due-intent table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresDueIntentBacklog(StorageTable table)
    {
        // Quoting checks the names.
        PostgresSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<DueIntentBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken = default
    ) => PostgresDueIntentDiagnostics.ReadBacklogAsync(transaction, _table, cancellationToken);
}
