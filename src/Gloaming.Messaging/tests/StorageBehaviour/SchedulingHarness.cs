using System.Data.Common;
using Gloaming.Json;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

namespace Gloaming.Messaging.StorageBehaviour;

// A storage path's harness plus the due-intent, contribution and recurrence tables in the same
// database, and the stores bound to them.
public abstract class SchedulingHarness<TStore>(StorageHarness<TStore> storage) : IAsyncDisposable
{
    public StorageHarness<TStore> Storage { get; } = storage;

    // The quoted names the suite reads stored state from.
    public abstract string DueIntentTable { get; }
    public abstract string SetTable { get; }
    public abstract string ContributionTable { get; }

    public abstract IDueIntents<TStore> DueIntents(
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    );

    public abstract Task<int> DeleteClosedAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset closedBefore,
        int batchSize
    );

    public abstract IContributionSets<TStore> ContributionSets(
        IOutbox<TStore> outbox,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes,
        int maximumExpected = 100
    );

    // Recurrence over the same due intents: one generation, registered and then planned.
    public abstract Task RegisterGenerationAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RecurrenceDefinition definition
    );

    public abstract Task<RecurrencePlan> PlanGenerationAsync(
        DbTransaction transaction,
        RecurringIntentKey key,
        RecurrenceDefinition definition,
        DateTimeOffset observedAt,
        Func<RecurringOccurrence, OutgoingMessage> envelope
    );

    public IContributionSets<TStore> ContributionSets() => ContributionSets(Storage.Outbox);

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
