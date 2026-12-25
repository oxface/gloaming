using System.Data.Common;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Agents.Behaviour;

// A transaction that the caller began with SQL text, which EF doesn't know. Without a current
// transaction these stores write through EF's save, which begins none for a single row. One that it
// began would nest inside the caller's where the driver doesn't refuse it.
public abstract partial class PersistenceBehaviour
{
    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    public async Task StoreWrite_InsideATransactionBegunAsText_BeginsNoneAndRollsBackWithTheCallerTransaction(
        string record
    )
    {
        var transactions = new TransactionCount();
        await using var database = new DemoContext(Options(await DatabaseAsync(), transactions));
        await database.Database.OpenConnectionAsync(Token);
        var store = await StoreCallAsync(database, record);

        await database.Database.ExecuteSqlRawAsync("BEGIN TRANSACTION", Token);
        await store();
        Assert.Equal(1, await RowsAsync());
        await database.Database.ExecuteSqlRawAsync("ROLLBACK", Token);

        Assert.Equal(0, await RowsAsync());
        Assert.Equal(0, transactions.Started);

        async Task<int> RowsAsync() =>
            await database.Set<AgentHistorySnapshot>().CountAsync(Token)
            + await database.Set<AgentCheckpoint>().CountAsync(Token);
    }

    // Counts the transactions EF is about to begin for the caller's context and the stores' own.
    private sealed class TransactionCount : DbTransactionInterceptor
    {
        public int Started { get; private set; }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }
}
