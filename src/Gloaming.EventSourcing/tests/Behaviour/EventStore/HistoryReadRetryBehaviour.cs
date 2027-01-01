using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The reads of an EventHistoryReader over a context whose execution strategy retries.
public abstract class HistoryReadRetryBehaviour(TestDatabase provider)
{
    public enum Part
    {
        Whole = 1,
        BeforeAVersion = 2,
        AfterAVersion = 3,
    }

    [Theory]
    [InlineData(Part.Whole)]
    [InlineData(Part.BeforeAVersion)]
    [InlineData(Part.AfterAVersion)]
    public async Task TransientFailure_OfAReadWithoutATransaction_IsRepeatedByTheStrategy(Part part)
    {
        var (connection, stream) = await SeedStreamAsync();
        var faults = new TransactionFaults(FaultPoint.Read, provider.TransientFailure);
        await using var database = new LedgerDatabase(Retrying(connection, faults));

        var events = await ReadAsync(database, stream, part);

        Assert.Equal(Versions(part), events.Select(item => item.StreamVersion));
        Assert.Single(faults.Thrown);
    }

    // The strategy repeats the transaction with the read in it, and never the read alone.
    [Theory]
    [InlineData(Part.Whole)]
    [InlineData(Part.BeforeAVersion)]
    [InlineData(Part.AfterAVersion)]
    public async Task TransientFailure_OfAReadInATransactionInsideTheStrategy_RepeatsTheTransaction(
        Part part
    )
    {
        var (connection, stream) = await SeedStreamAsync();
        var faults = new TransactionFaults(FaultPoint.Read, provider.TransientFailure);
        var options = Retrying(connection, faults);
        await using var outer = new LedgerDatabase(options);

        var events = await outer
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async token =>
                {
                    await using var database = new LedgerDatabase(options);
                    await using var transaction = await database.Database.BeginTransactionAsync(
                        token
                    );
                    var read = await ReadAsync(database, stream, part);
                    await transaction.CommitAsync(token);
                    return read;
                },
                Token
            );

        Assert.Equal(Versions(part), events.Select(item => item.StreamVersion));
        Assert.Single(faults.Thrown);
        Assert.Equal(2, faults.Begun.Count);
        Assert.Equal(1, faults.Commits);
    }

    [Theory]
    [InlineData(Part.Whole)]
    [InlineData(Part.BeforeAVersion)]
    [InlineData(Part.AfterAVersion)]
    public async Task Read_InATransactionOutsideTheStrategy_IsRefused(Part part)
    {
        var (connection, stream) = await SeedStreamAsync();
        var faults = new TransactionFaults(FaultPoint.Read, provider.TransientFailure);
        await using var database = new LedgerDatabase(Retrying(connection, faults));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReadAsync(database, stream, part)
        );

        Assert.Empty(faults.Thrown);
    }

    private static long[] Versions(Part part) =>
        part switch
        {
            Part.BeforeAVersion => [1],
            Part.AfterAVersion => [2],
            _ => [1, 2],
        };

    private static Task<IReadOnlyList<ReplayedEvent<Movement>>> ReadAsync(
        LedgerDatabase database,
        LedgerStream stream,
        Part part
    )
    {
        var reader = new LedgerHistoryReader(database);
        return part switch
        {
            Part.BeforeAVersion => reader.ReadBeforeAsync(stream, 2, cancellationToken: Token),
            Part.AfterAVersion => reader.ReadAfterAsync(stream, 1, cancellationToken: Token),
            _ => reader.ReadAsync(stream, cancellationToken: Token),
        };
    }

    private async Task<(string Connection, LedgerStream Stream)> SeedStreamAsync()
    {
        var (connection, id) = await SeedAsync(provider);
        await using var database = Open(provider, connection);
        return (
            connection,
            await database
                .Set<LedgerStream>()
                .AsNoTracking()
                .SingleAsync(row => row.Id == id, Token)
        );
    }

    private DbContextOptions<LedgerDatabase> Retrying(string connection, TransactionFaults faults)
    {
        var options = new DbContextOptionsBuilder<LedgerDatabase>();
        options.UseLedger(provider, connection, maxRetryCount: 1).AddInterceptors(faults);
        return options.Options;
    }
}
