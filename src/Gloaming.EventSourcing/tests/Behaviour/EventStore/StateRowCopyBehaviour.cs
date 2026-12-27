using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// An append and a rebuild copy the new state row onto the one that was read. This row holds the
// state in mutable objects, one for each way that EF maps an object without a navigation.
public abstract class StateRowCopyBehaviour(TestDatabase provider)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("append")]
    [InlineData("rebuild")]
    public async Task State_SavedOverAnEarlierRow_IsTheNewState(string save)
    {
        var (connection, id) = await SeedAsync();
        if (save == "append")
        {
            await AppendAsync(connection, id, 5, new StateMapping());
            await AssertStateAsync(connection, 2, 15);
            return;
        }

        await using (var database = Open(connection))
        {
            var row = await database.Set<StateRow>().SingleAsync(Token);
            row.Write(99);
            database.Entry(row).State = EntityState.Modified;
            await database.SaveChangesAsync(Token);
        }

        await AssertStateAsync(connection, 1, 99);
        await using (var database = Open(connection))
        {
            await StateRowSteps.RebuildAsync(database, new StateMapping(), id, Token);
        }

        await AssertStateAsync(connection, 1, 10);
    }

    // EF compares the new row with the loaded one, and here both hold the same changed objects.
    [Fact]
    public async Task LoadedObjects_ChangedInPlaceAndHandedBack_AreStoredByTheNextAppend()
    {
        var (connection, id) = await SeedAsync();
        await using (var database = Open(connection))
        {
            // A column that the row type has no member for, so no mapping can set it.
            await database
                .Set<StateRow>()
                .ExecuteUpdateAsync(
                    set => set.SetProperty(row => EF.Property<int>(row, "Label"), 7),
                    Token
                );
        }

        await AppendAsync(connection, id, 5, new InPlaceMapping());

        await AssertStateAsync(connection, 2, 15);
        await using var read = Open(connection);
        Assert.Equal(
            7,
            await read.Set<StateRow>()
                .Select(row => EF.Property<int>(row, "Label"))
                .SingleAsync(Token)
        );
    }

    private async Task<(string Connection, Guid Id)> SeedAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        Guid id = Guid.NewGuid();
        await using (var database = Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
        }

        await AppendAsync(connection, id, 10, new StateMapping());
        await AssertStateAsync(connection, 1, 10);
        return (connection, id);
    }

    private StateDatabase Open(string connection) =>
        new(
            provider.Use(new DbContextOptionsBuilder<StateDatabase>(), connection).Options,
            provider
        );

    private async Task AppendAsync(
        string connection,
        Guid id,
        int amount,
        AggregateStateMapping<Ledger, StateRow> mapping
    )
    {
        await using var database = Open(connection);
        await StateRowSteps.AppendAsync(database, mapping, id, amount, Token);
    }

    private async Task AssertStateAsync(string connection, long version, int amount)
    {
        await using var database = Open(connection);
        var row = await database.Set<StateRow>().AsNoTracking().SingleAsync(Token);
        Assert.Equal(version, row.Version);
        Assert.Equal(Enumerable.Repeat(amount, 5), row.Read());
    }

    private sealed class Total
    {
        public int Amount { get; set; }
    }

    private sealed class StateRow : IInlineStateRecord
    {
        public Guid LedgerId { get; set; }
        public long Version { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public Total Columns { get; set; } = new();
        public Total Json { get; set; } = new();
        public List<Total> JsonList { get; set; } = [];
        public List<int> Numbers { get; set; } = [];
        public Total Converted { get; set; } = new();

        public void Write(int amount)
        {
            Columns.Amount = amount;
            Json.Amount = amount;
            JsonList.Clear();
            JsonList.Add(new() { Amount = amount });
            Numbers.Clear();
            Numbers.Add(amount);
            Converted.Amount = amount;
        }

        public int[] Read() =>
            [
                Columns.Amount,
                Json.Amount,
                Assert.Single(JsonList).Amount,
                Assert.Single(Numbers),
                Converted.Amount,
            ];
    }

    private sealed class StateDatabase(
        DbContextOptions<StateDatabase> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<LedgerStream, StoredEventRecord>();
            provider.MapJson(modelBuilder.Entity<StoredEventRecord>().Property(row => row.Payload));
            var state = modelBuilder.Entity<StateRow>();
            state.HasKey(row => row.LedgerId);
            state.HasOne<LedgerStream>().WithMany().HasForeignKey(row => row.LedgerId);
            state.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
            state.ComplexProperty(row => row.Columns);
            state.ComplexProperty(row => row.Json, json => json.ToJson());
            state.ComplexCollection(row => row.JsonList, json => json.ToJson());
            state
                .Property(row => row.Converted)
                .HasConversion(total => total.Amount, amount => new Total { Amount = amount });
            state.Property<int>("Label");
        }
    }

    private sealed class StateMapping : AggregateStateMapping<Ledger, StateRow>
    {
        public override Ledger ToAggregate(StateRow stateRow) =>
            new(stateRow.LedgerId, stateRow.Version, new(stateRow.Columns.Amount));

        public override StateRow ToRow(Ledger aggregate)
        {
            var row = new StateRow();
            row.Write(aggregate.State!.Amount);
            return row;
        }
    }

    // Stands for an aggregate that keeps the loaded objects and changes them.
    private sealed class InPlaceMapping : AggregateStateMapping<Ledger, StateRow>
    {
        private StateRow _loaded = null!;

        public override Ledger ToAggregate(StateRow stateRow)
        {
            _loaded = stateRow;
            return new(stateRow.LedgerId, stateRow.Version, new(stateRow.Columns.Amount));
        }

        public override StateRow ToRow(Ledger aggregate)
        {
            _loaded.Write(aggregate.State!.Amount);
            return new()
            {
                Columns = _loaded.Columns,
                Json = _loaded.Json,
                JsonList = _loaded.JsonList,
                Numbers = _loaded.Numbers,
                Converted = _loaded.Converted,
            };
        }
    }
}
