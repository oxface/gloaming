using System.Globalization;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The documented limit that a state row names its version and time, not the code that wrote it, and
// the README's remedy: a definition number inside the state body. The older code is the ledger
// consumer, which keeps whole units; the newer code keeps the same member in cents.
public sealed class StateDefinitionTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    // The limit, not the wish: the row is at the stream's version, so the newer code trusts it.
    [Fact]
    public async Task InlineState_OverwrittenByOlderCodeAfterRegeneration_IsAcceptedWithAWrongValue()
    {
        var (connection, id) = await SeedAsync(_provider);
        await RegenerateAsync(connection, id, new CentStateMapping());
        Assert.Equal((2, 1500), await LoadAsync(connection, id, new CentStateMapping()));

        await AppendWithOlderCodeAsync(connection, id);

        Assert.Equal((3, 1501), await LoadAsync(connection, id, new CentStateMapping()));
        await RegenerateAsync(connection, id, new CentStateMapping());
        Assert.Equal((3, 1600), await LoadAsync(connection, id, new CentStateMapping()));
    }

    // The limit, not the wish: no older writer is needed when the rows are not regenerated.
    [Fact]
    public async Task InlineState_NotRegeneratedAfterEvolveChanged_IsAcceptedAndExtended()
    {
        var (connection, id) = await SeedAsync(_provider);

        await using (var database = Open(_provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var store = new CentStore(database, new CentStateMapping());
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            Assert.Equal(15, ledger.State!.Amount);
            ledger.Move(1);
            await store.AppendAsync(ledger, Token);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal((3, 115), await LoadAsync(connection, id, new CentStateMapping()));
        await RegenerateAsync(connection, id, new CentStateMapping());
        Assert.Equal((3, 1600), await LoadAsync(connection, id, new CentStateMapping()));
    }

    [Fact]
    public async Task DefinitionNumber_DroppedByAnOlderWriter_IsRefusedUntilTheStreamIsRegenerated()
    {
        var (connection, id) = await SeedAsync(_provider);
        var numbered = new NumberedStateMapping(2);
        await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(connection, id, numbered));
        await RegenerateAsync(connection, id, numbered);
        Assert.Equal((2, 1500), await LoadAsync(connection, id, numbered));
        // An older node that checks its own number refuses the regenerated row.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LoadAsync(connection, id, new NumberedStateMapping(1))
        );

        await AppendWithOlderCodeAsync(connection, id);

        await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(connection, id, numbered));
        await RegenerateAsync(connection, id, numbered);
        Assert.Equal((3, 1600), await LoadAsync(connection, id, numbered));
    }

    // Why the number is in the body: an older writer replaces the whole body, but leaves a column
    // that its model does not map as the newer code wrote it.
    [Fact]
    public async Task DefinitionNumber_InAColumnTheOlderWriterDoesNotMap_SurvivesItsAppend()
    {
        var (connection, id) = await SeedAsync(_provider);
        await RegenerateAsync(connection, id, new CentStateMapping());
        string balances = LedgerTable(_provider, "balances");
        await ExecuteAsync(
            _provider,
            connection,
            $"ALTER TABLE {balances} ADD COLUMN definition INTEGER NOT NULL DEFAULT 0"
        );
        await ExecuteAsync(_provider, connection, $"UPDATE {balances} SET definition = 2");

        await AppendWithOlderCodeAsync(connection, id);

        await using var read = _provider.Connect(connection);
        await read.OpenAsync(Token);
        await using var command = read.CreateCommand();
        command.CommandText = $"SELECT definition FROM {balances}";
        Assert.Equal(
            2,
            Convert.ToInt32(await command.ExecuteScalarAsync(Token), CultureInfo.InvariantCulture)
        );
        Assert.Equal((3, 1501), await LoadAsync(connection, id, new CentStateMapping()));
    }

    private async Task AppendWithOlderCodeAsync(string connection, Guid id)
    {
        await using var database = Open(_provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private async Task<(long Version, int Amount)> LoadAsync(
        string connection,
        Guid id,
        AggregateStateMapping<CentLedger, BalanceRow> mapping
    )
    {
        await using var database = Open(_provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var ledger = (
            await new CentStore(database, mapping).GetForWritingAsync(id, cancellationToken: Token)
        )!;
        return (ledger.Version, ledger.State!.Amount);
    }

    private async Task RegenerateAsync(
        string connection,
        Guid id,
        AggregateStateMapping<CentLedger, BalanceRow> mapping
    )
    {
        await using var database = Open(_provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.NotNull(await new CentRebuilder(database, mapping).RebuildAsync(id, Token));
        await transaction.CommitAsync(Token);
    }

    private sealed class CentLedger(Guid id, long version, Balance? state)
        : EventSourcedAggregate<Balance, Movement>(id, version, state)
    {
        public void Move(int amount) => ApplyChanges([new(amount)]);

        public static Balance Fold(Balance? state, IEnumerable<Movement> events) =>
            new((state?.Amount ?? 0) + events.Sum(item => item.Amount * 100));

        protected override Balance Evolve(Balance? state, IReadOnlyList<Movement> events) =>
            Fold(state, events);

        protected override void ValidateCandidate(Balance candidate) { }
    }

    private sealed class CentStateMapping : AggregateStateMapping<CentLedger, BalanceRow>
    {
        public override CentLedger ToAggregate(BalanceRow stateRow) =>
            new(stateRow.LedgerId, stateRow.Version, stateRow.State.Deserialize<Balance>()!);

        public override BalanceRow ToRow(CentLedger aggregate) =>
            new() { State = JsonSerializer.SerializeToElement(aggregate.State) };
    }

    private sealed record NumberedBalance(int Definition, int Amount);

    private sealed class NumberedStateMapping(int definition)
        : AggregateStateMapping<CentLedger, BalanceRow>
    {
        public override CentLedger ToAggregate(BalanceRow stateRow)
        {
            var body = stateRow.State.Deserialize<NumberedBalance>()!;
            if (body.Definition != definition)
                throw new InvalidDataException(
                    $"The state was written by definition {body.Definition}, not {definition}."
                );

            return new(stateRow.LedgerId, stateRow.Version, new Balance(body.Amount));
        }

        public override BalanceRow ToRow(CentLedger aggregate) =>
            new()
            {
                State = JsonSerializer.SerializeToElement(
                    new NumberedBalance(definition, aggregate.State!.Amount)
                ),
            };
    }

    private sealed class CentStore(
        LedgerDatabase database,
        AggregateStateMapping<CentLedger, BalanceRow> mapping
    )
        : InlineStateEventStore<CentLedger, Movement, LedgerStream, StoredEventRecord, BalanceRow>(
            database,
            new MovementMapping(),
            mapping,
            TimeProvider.System
        )
    {
        protected override LedgerStream CreateStream(Guid id) => new();
    }

    private sealed class CentRebuilder(
        LedgerDatabase database,
        AggregateStateMapping<CentLedger, BalanceRow> mapping
    )
        : AggregateRebuilder<CentLedger, Movement, LedgerStream, BalanceRow>(
            database,
            "ledger",
            mapping,
            new LedgerHistoryReader(database)
        )
    {
        protected override CentLedger Rehydrate(
            LedgerStream observedStream,
            IReadOnlyList<Movement> events
        ) => new(observedStream.Id, observedStream.Version, CentLedger.Fold(null, events));
    }

    private sealed class MovementMapping
        : EventRecordMapping<Movement, LedgerStream, StoredEventRecord>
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
