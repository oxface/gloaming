using System.Collections;
using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// What the caller of a load or a rebuild receives when the consumer's code that it calls with the
// token fails: the load of an aggregate, the reader of a stream's history, and the save that the
// context overrides. The database decides nothing here, so SQLite stands for all of them.
public sealed class ConsumerCodeCancellationTests(SqliteFixture sqlite)
{
    // Each can throw before it returns its task, and a reader after it returned its list.
    private static readonly string[] Reads =
    [
        "load",
        "load before its task",
        "read",
        "read before its task",
        "read's list",
    ];

    private static readonly string[] Code = [.. Reads, "save", "save before its task"];

    private readonly SqliteDatabase _provider = new(sqlite);

    public static TheoryData<string> AllCode { get; } = new(Code);

    public static TheoryData<string> CodeWithItsOwnRefusal { get; } = new(Reads);

    public static TheoryData<string, string> CodeAndReports { get; } =
        new MatrixTheoryData<string, string>(
            Code,
            ["another token", "statement", "wrapped statement"]
        );

    [Theory]
    [MemberData(nameof(CodeAndReports))]
    public async Task ConsumerCode_ReportingTheCancellationItsOwnWay_ThrowsTheCallersCancellation(
        string code,
        string reported
    )
    {
        Exception failure = reported switch
        {
            "another token" => new OperationCanceledException(
                new CancellationToken(canceled: true)
            ),
            "statement" => new CancelledStatement(),
            _ => new InvalidDataException("The read failed.", new CancelledStatement()),
        };

        var (caller, thrown) = await RunAsync(code, failure, cancel: true);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // A refusal from inside a save looks like EF's own failure for a cancelled statement, so only
    // the consumer's reads keep theirs.
    [Theory]
    [MemberData(nameof(CodeWithItsOwnRefusal))]
    public async Task ConsumerCode_RefusingAfterTheCallerCancelled_ThrowsTheRefusal(string code)
    {
        var refusal = new InvalidOperationException("refused by the consumer");

        var (_, thrown) = await RunAsync(code, refusal, cancel: true);

        Assert.Same(refusal, thrown);
    }

    [Theory]
    [MemberData(nameof(AllCode))]
    public async Task ConsumerCode_FailingWithoutCancellation_ThrowsThatFailure(string code)
    {
        var failure = new CancelledStatement();

        var (_, thrown) = await RunAsync(code, failure, cancel: false);

        Assert.Same(failure, thrown);
    }

    private async Task<(CancellationToken Caller, Exception? Thrown)> RunAsync(
        string code,
        Exception failure,
        bool cancel
    )
    {
        var (connection, id) = await SeedAsync(_provider);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failing = new Failing(code, cancel ? caller : null, failure);
        await using var database = new OwnLedger(
            new DbContextOptionsBuilder<LedgerDatabase>().UseLedger(_provider, connection).Options,
            failing
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        var thrown = await Record.ExceptionAsync(() =>
            code.StartsWith("load", StringComparison.Ordinal)
                ? new Store(database, failing).GetForWritingAsync(
                    id,
                    cancellationToken: caller.Token
                )
                : new Rebuilder(database, failing).RebuildAsync(id, caller.Token)
        );

        return (caller.Token, thrown);
    }

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    // The part of the consumer's code that fails, after it cancelled the caller if one is given.
    private sealed class Failing(string code, CancellationTokenSource? caller, Exception failure)
    {
        public Task<T> RunAsync<T>(string at, Func<Task<T>> work)
        {
            if (code == at + " before its task")
                Throw();

            return code == at ? FailAsync<T>() : work();
        }

        public bool Fails(string at) => code == at;

        public void Throw()
        {
            caller?.Cancel();
            throw failure;
        }

        private async Task<T> FailAsync<T>()
        {
            if (caller is not null)
                await caller.CancelAsync();
            throw failure;
        }
    }

    private sealed class OwnLedger(DbContextOptions<LedgerDatabase> options, Failing failing)
        : LedgerDatabase(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            failing.RunAsync("save", () => base.SaveChangesAsync(cancellationToken));
    }

    private sealed class Store(LedgerDatabase database, Failing failing)
        : EventStore<Ledger, Movement, LedgerStream, StoredEventRecord>(
            database,
            new Records(),
            TimeProvider.System
        )
    {
        protected override LedgerStream CreateStream(Guid id) => new();

        protected override Task<Ledger> LoadAggregateAsync(
            LedgerStream stream,
            CancellationToken cancellationToken
        ) => failing.RunAsync<Ledger>("load", () => throw new NotSupportedException());
    }

    private sealed class Records : EventRecordMapping<Movement, LedgerStream, StoredEventRecord>
    {
        public override string StreamType => "ledger";

        public override StoredEventRecord ToRow(Movement @event, LedgerStream observedStream) =>
            throw new NotSupportedException();
    }

    private sealed class Rebuilder(LedgerDatabase database, Failing failing)
        : AggregateRebuilder<Ledger, Movement, LedgerStream, BalanceRow>(
            database,
            "ledger",
            new LedgerStateMapping(),
            new Reader(new LedgerHistoryReader(database), failing)
        )
    {
        protected override Ledger Rehydrate(LedgerStream header, IReadOnlyList<Movement> events) =>
            new(header.Id, header.Version, Ledger.Fold(events));
    }

    private sealed class Reader(
        IEventHistoryReader<Movement, LedgerStream> history,
        Failing failing
    ) : IEventHistoryReader<Movement, LedgerStream>
    {
        public Task<IReadOnlyList<ReplayedEvent<Movement>>> ReadAsync(
            LedgerStream observedStream,
            long? throughVersion = null,
            CancellationToken cancellationToken = default
        ) => failing.RunAsync("read", async () =>
            {
                var events = await history.ReadAsync(
                    observedStream,
                    throughVersion,
                    cancellationToken
                );
                return failing.Fails("read's list") ? new LazyList(events, failing) : events;
            });
    }

    // Gives its events, then fails.
    private sealed class LazyList(IReadOnlyList<ReplayedEvent<Movement>> events, Failing failing)
        : IReadOnlyList<ReplayedEvent<Movement>>
    {
        public int Count => events.Count;

        public ReplayedEvent<Movement> this[int index] => events[index];

        public IEnumerator<ReplayedEvent<Movement>> GetEnumerator()
        {
            foreach (var each in events)
                yield return each;

            failing.Throw();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
