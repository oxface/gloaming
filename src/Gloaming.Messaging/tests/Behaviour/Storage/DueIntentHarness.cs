using System.Data.Common;
using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// A storage path's harness plus the due-intent table in the same database, and the due-intent store
// bound to it.
public abstract class DueIntentHarness<TStore>(StorageHarness<TStore> storage) : IAsyncDisposable
{
    public StorageHarness<TStore> Storage { get; } = storage;

    // The quoted name the suite reads stored state from.
    public abstract string DueIntentTable { get; }

    public abstract IDueIntents<TStore> DueIntents(
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    );

    // The due-intent table's backlog and retention registrations, whose roles the next two operations
    // resolve.
    protected abstract void RegisterBacklogAndRetention(IServiceCollection services);

    public Task<DueIntentBacklogSnapshot> BacklogAsync(
        DbTransaction transaction,
        CancellationToken? token = null
    ) =>
        StorageHarness<TStore>
            .Registered<IDueIntentBacklog<TStore>>(RegisterBacklogAndRetention)
            .ReadBacklogAsync(transaction, token ?? TestContext.Current.CancellationToken);

    public Task<int> DeleteClosedAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset closedBefore,
        int batchSize,
        CancellationToken? token = null
    ) =>
        StorageHarness<TStore>
            .Registered<IDueIntentRetention<TStore>>(RegisterBacklogAndRetention)
            .DeleteClosedBatchAsync(
                transaction,
                scopeKey,
                closedBefore,
                batchSize,
                token ?? TestContext.Current.CancellationToken
            );

    // Waits until the competitor waits for another operation's open transaction, where the database
    // shows it.
    public abstract Task WaitUntilBlockedAsync(Task competitor);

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
