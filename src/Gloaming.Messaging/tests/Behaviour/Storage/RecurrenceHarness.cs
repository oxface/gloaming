using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.StorageBehaviour;

// A storage path's harness plus the due-intent and generation tables in the same database, and
// recurrence bound to them.
public abstract class RecurrenceHarness<TStore>(StorageHarness<TStore> storage) : IAsyncDisposable
{
    public StorageHarness<TStore> Storage { get; } = storage;

    // The quoted names the suite reads stored state from.
    public abstract string DueIntentTable { get; }
    public abstract string GenerationTable { get; }

    public abstract RecurringIntents<TStore> Recurrence { get; }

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
