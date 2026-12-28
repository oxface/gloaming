using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The same while a statement waits on the server for another session's lock. A single-writer
// database shows no such wait.
public abstract class ServerRegenerationCancellationBehaviour(TestDatabase provider)
    : RegenerationCancellationBehaviour(provider)
{
    [Fact]
    public Task Regeneration_CancelledWhileItsReadWaits_ThrowsOperationCanceled() =>
        CancelledWhileWaitingAsync(Provider.LockTableSql("ledger", "event_streams"));

    // Reads pass the row lock, so the operation reaches its save and waits there.
    [Fact]
    public Task Regeneration_CancelledWhileItsSaveWaits_ThrowsOperationCanceled() =>
        CancelledWhileWaitingAsync(
            $"UPDATE {LedgerTable(Provider, "event_streams")} SET version = version"
        );

    private async Task CancelledWhileWaitingAsync(string holdSql)
    {
        var (connection, id) = await SeedAsync(Provider);
        await using var holder = Provider.Connect(connection);
        await holder.OpenAsync(Token);
        await using var holding = await holder.BeginTransactionAsync(Token);
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = holding;
            hold.CommandText = holdSql;
            await hold.ExecuteNonQueryAsync(Token);
        }

        await using var container = Services(connection).BuildServiceProvider();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = Executor(container)
            .RegenerateAsync(id, new(), cancellationToken: caller.Token);
        await Provider.WaitForBlockedSessionAsync(connection, Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
    }
}
