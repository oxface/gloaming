using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// What a caller who cancelled receives from a load, a read or a rebuild while its statement waits on
// the server for another session's lock. A single-writer database shows no such wait.
public abstract class ServerReadCancellationBehaviour(TestDatabase provider)
{
    [Theory]
    [InlineData("load", "event_streams")]
    [InlineData("load from events", "event_streams")]
    [InlineData("state", "balances")]
    [InlineData("history", "events")]
    [InlineData("history before", "events")]
    [InlineData("history after", "events")]
    [InlineData("rebuild", "event_streams")]
    public Task Operation_CancelledWhileItsReadWaits_ThrowsTheCallersCancellation(
        string operation,
        string table
    ) =>
        CancelWhileItWaitsAsync(
            operation,
            provider.LockTableSql("ledger", table),
            beforeCommand: "SELECT"
        );

    // The refusal comes before the statement and is no cancellation.
    [Fact]
    public async Task StateRead_WithACancelledTokenAfterTheTransactionEndedUnderneathEf_IsRejected()
    {
        var (connection, _) = await SeedAsync(provider);
        await using var database = Open(provider, connection);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.GetDbTransaction().CommitAsync(Token);
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new InlineStateReader<LedgerStream, BalanceRow>(database).ReadAsync(
                stream,
                caller.Token
            )
        );
    }

    // Another session takes the lock just before the operation's first command that contains the text,
    // so that this command waits on the server and every earlier one passes.
    protected async Task CancelWhileItWaitsAsync(
        string operation,
        string lockSql,
        string beforeCommand
    )
    {
        var (connection, id) = await SeedAsync(provider);
        LedgerStream stream;
        await using (var reading = Open(provider, connection))
            stream = await reading.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        await using var hold = new CommandHold(provider, connection, lockSql, beforeCommand);
        await using var database = Open(provider, connection, hold);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = RunAsync();
        await provider.WaitForBlockedSessionAsync(connection, Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);

        Task RunAsync() =>
            operation switch
            {
                "load" => new LedgerStore(database).GetForWritingAsync(
                    id,
                    cancellationToken: caller.Token
                ),
                "load from events" => new RawLedgerStore(database).GetForWritingAsync(
                    id,
                    cancellationToken: caller.Token
                ),
                "state" => new InlineStateReader<LedgerStream, BalanceRow>(database).ReadAsync(
                    stream,
                    caller.Token
                ),
                "history" => new LedgerHistoryReader(database).ReadAsync(
                    stream,
                    cancellationToken: caller.Token
                ),
                "history before" => new LedgerHistoryReader(database).ReadBeforeAsync(
                    stream,
                    cancellationToken: caller.Token
                ),
                "history after" => new LedgerHistoryReader(database).ReadAfterAsync(
                    stream,
                    0,
                    cancellationToken: caller.Token
                ),
                _ => new LedgerRebuilder(database).RebuildAsync(id, caller.Token),
            };
    }

    // The same streams without the inline state, so the store reads the header alone.
    private sealed class RawLedgerStore(LedgerDatabase database)
        : EventStore<Ledger, Movement, LedgerStream, StoredEventRecord>(
            database,
            new Records(),
            TimeProvider.System
        )
    {
        protected override LedgerStream CreateStream(Guid id) => new();

        protected override async Task<Ledger> LoadAggregateAsync(
            LedgerStream stream,
            CancellationToken cancellationToken
        )
        {
            var history = await new LedgerHistoryReader(database).ReadAsync(
                stream,
                cancellationToken: cancellationToken
            );
            return new(stream.Id, stream.Version, Ledger.Fold(history.Select(item => item.Event)));
        }

        private sealed class Records : EventRecordMapping<Movement, LedgerStream, StoredEventRecord>
        {
            public override string StreamType => "ledger";

            public override StoredEventRecord ToRow(Movement @event, LedgerStream observedStream) =>
                new()
                {
                    EventName = "movement",
                    SchemaVersion = 1,
                    Payload = JsonSerializer.SerializeToElement(@event),
                };
        }
    }
}
