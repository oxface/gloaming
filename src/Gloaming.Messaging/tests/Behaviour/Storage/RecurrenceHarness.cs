using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// A storage path's harness plus the due-intent and generation tables in the same database, and
// recurrence bound to them.
public abstract class RecurrenceHarness<TStore>(StorageHarness<TStore> storage) : IAsyncDisposable
{
    public StorageHarness<TStore> Storage { get; } = storage;

    // The quoted names the suite reads stored state from.
    public abstract string DueIntentTable { get; }
    public abstract string GenerationTable { get; }

    public abstract IRecurringIntents<TStore> Recurrence { get; }

    // Changes stored rows directly, as only another writer could, and returns how many.
    public async Task<int> ExecuteAsync(string sql)
    {
        await using var command = Storage.Reads.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public async Task<long> CountAsync(string table, string where = "1 = 1")
    {
        await using var command = Storage.Reads.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table} WHERE {where}";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(TestContext.Current.CancellationToken),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }

    // A time column of the only row of a table, or null while it is empty.
    public async Task<DateTimeOffset?> TimeAsync(string table, string column)
    {
        await using var command = Storage.Reads.CreateCommand();
        command.CommandText = $"SELECT {column} FROM {table}";
        object stored = (await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        return stored is DBNull ? null : StoredTime.Read(stored);
    }

    // Runs one operation in its own committed transaction.
    public async Task<T> CommitAsync<T>(Func<DbTransaction, Task<T>> operation)
    {
        await using var transaction = await Storage.BeginAsync();
        var result = await operation(transaction.Transaction);
        await transaction.CommitAsync();
        return result;
    }

    public Task CommitAsync(Func<DbTransaction, Task> operation) =>
        CommitAsync(async transaction =>
        {
            await operation(transaction);
            return true;
        });

    // Runs one operation in a transaction that then rolls back.
    public async Task RolledBackAsync(Func<DbTransaction, Task> operation)
    {
        await using var transaction = await Storage.BeginAsync();
        await operation(transaction.Transaction);
        await transaction.RollbackAsync();
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return Storage.DisposeAsync();
    }
}
