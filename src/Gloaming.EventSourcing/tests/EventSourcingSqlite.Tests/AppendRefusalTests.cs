using Gloaming.EventSourcing.CounterStorage;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.EventStoreBehaviour.Storage;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using StoredEventRecord = Gloaming.EventSourcing.CounterStorage.StoredEventRecord;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// What the store refuses before it tracks anything. An append runs no command of its own, so one
// database file is enough; AppendBehaviour has what each database stores.
public sealed class AppendRefusalTests(SqliteFixture sqlite)
    : AppendProof(new SqliteDatabase(sqlite))
{
    [Theory]
    [InlineData("empty")]
    [InlineData("later-encoder")]
    [InlineData("reused-row")]
    [InlineData("schema")]
    [InlineData("payload")]
    [InlineData("null-payload")]
    [InlineData("name")]
    [InlineData("aggregate-version")]
    [InlineData("expected-version")]
    [InlineData("null-fact")]
    [InlineData("cancelled")]
    public async Task FailedAppend_ForBadInputOrCancellation_TracksNothing(string fault)
    {
        string connection = await SeedAsync();
        await using var database = Database(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var mapping = new TestRecordAdapter(fault);
        var store = new AmountStore(database, new CounterClock(), records: mapping);
        var aggregate = (
            await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
        )!;
        aggregate.Facts = fault == "empty" ? [] : [new(1), new(2)];
        aggregate.Version += aggregate.Facts.Length;
        if (fault == "aggregate-version")
            aggregate.Version++;
        if (fault == "expected-version")
            aggregate.ExpectedVersion++;
        if (fault == "null-fact")
            aggregate.Facts[1] = null!;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var append = () =>
            store.AppendAsync(aggregate, fault == "cancelled" ? cancelled.Token : Token);
        if (fault == "cancelled")
            await Assert.ThrowsAsync<OperationCanceledException>(append);
        else if (fault == "later-encoder")
            Assert.Same(mapping.Failure, await Assert.ThrowsAsync<InvalidDataException>(append));
        else if (fault is "empty" or "reused-row" or "aggregate-version" or "expected-version")
            await Assert.ThrowsAsync<InvalidOperationException>(append);
        else
            await Assert.ThrowsAnyAsync<ArgumentException>(append);
        Assert.Empty(database.ChangeTracker.Entries());
        await AssertCounterAsync(connection, 2, 17);
    }

    // The token is cancelled after the last event is encoded, so only the check that follows the
    // state encoding is left to refuse the append.
    [Fact]
    public async Task InlineStateAppend_CancelledWhileEncodingTheState_TracksNothing()
    {
        var (connection, id) = await RebuildConsumer.SeedAsync(Provider);
        await using var database = RebuildConsumer.Open(Provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        using var cancellation = new CancellationTokenSource();
        var store = new LedgerStore(database, new CancellingStateMapping(cancellation));
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            store.AppendAsync(ledger, cancellation.Token)
        );

        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondLoad_OfAStreamTheContextAppendedTo_IsRejected(bool saved)
    {
        string connection = await SeedAsync();
        await using var database = Database(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new AmountStore(database, new CounterClock());
        await StageAsync(store);
        if (saved)
            await database.SaveChangesAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
        );
    }

    // The aggregate moves on to the version it saved and the header is no longer tracked, so only
    // the store's record of its first append is left to refuse the second.
    [Fact]
    public async Task SecondAppend_AfterOneLoad_IsRejected()
    {
        string connection = await SeedAsync();
        await using var database = Database(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new AmountStore(database, new CounterClock());
        var aggregate = await StageAsync(store);
        await database.SaveChangesAsync(Token);
        database.ChangeTracker.Clear();
        aggregate.ExpectedVersion = aggregate.Version;
        aggregate.Version++;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AppendAsync(aggregate, Token)
        );

        Assert.Empty(database.ChangeTracker.Entries());
    }

    // A version 7 id cannot carry a time before the Unix epoch, so a new stream whose recorded
    // time would be earlier fails before anything is tracked.
    [Fact]
    public async Task NewStream_RecordedBeforeTheUnixEpoch_IsRejectedWithoutTracking()
    {
        var (connection, _) = await RebuildConsumer.SeedAsync(Provider);
        Guid id = Guid.NewGuid();
        await using var database = RebuildConsumer.Open(Provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var clock = new CounterClock { Now = DateTimeOffset.UnixEpoch.AddMilliseconds(-1) };
        var store = new LedgerStore(database, clock: clock);
        Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.AppendAsync(Ledger.Create(id), Token)
        );

        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Fact]
    public void Store_OverAModelWithoutTheVersionToken_IsRejectedOnConstruction()
    {
        using var database = new TokenlessContext(
            Provider
                .Use(
                    new DbContextOptionsBuilder<TokenlessContext>(),
                    Provider.UnreachableConnection
                )
                .Options,
            Provider
        );
        Assert.Throws<InvalidOperationException>(() =>
            new AmountStore(database, new CounterClock())
        );
    }

    // Loads the seeded counter and appends one fact to it.
    private static async Task<AggregateProposal> StageAsync(AmountStore store)
    {
        var aggregate = (
            await store.GetForWritingAsync(DemoData.CounterId, cancellationToken: Token)
        )!;
        aggregate.Facts = [new(1)];
        aggregate.Version++;
        await store.AppendAsync(aggregate, Token);
        return aggregate;
    }

    private sealed class CancellingStateMapping(CancellationTokenSource cancellation)
        : AggregateStateMapping<Ledger, BalanceRow>
    {
        private readonly LedgerStateMapping _mapping = new();

        public override Ledger ToAggregate(BalanceRow state) => _mapping.ToAggregate(state);

        public override BalanceRow ToRow(Ledger aggregate)
        {
            cancellation.Cancel();
            return _mapping.ToRow(aggregate);
        }
    }

    private sealed class TokenlessContext(
        DbContextOptions<TokenlessContext> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigureEventSourcingStorage<EventStreamRecord, StoredEventRecord>();
            model
                .Entity<EventStreamRecord>()
                .Property(row => row.Version)
                .IsConcurrencyToken(false);
            provider.MapJson(model.Entity<StoredEventRecord>().Property(row => row.Payload));
        }
    }
}
