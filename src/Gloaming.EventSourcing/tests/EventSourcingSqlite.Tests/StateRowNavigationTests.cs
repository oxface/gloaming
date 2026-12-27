using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// What a state row's navigations may hold. EF code above the database decides it, so SQLite alone
// proves it.
public sealed class StateRowNavigationTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StateRow_WithAnOwnedType_IsRefusedOnConstructionNamingIt(bool json)
    {
        using var database = new OwnedDatabase(
            _provider
                .Use(new DbContextOptionsBuilder<OwnedDatabase>(), _provider.UnreachableConnection)
                // Each mapping is another model of the same context type.
                .EnableServiceProviderCaching(false)
                .Options,
            json
        );

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            new InlineStateReader<LedgerStream, OwnedRow>(database)
        );

        Assert.Contains($"{nameof(OwnedRow)}.{nameof(OwnedRow.Detail)}", refusal.Message);
        Assert.Contains("ComplexProperty", refusal.Message);
    }

    [Theory]
    [InlineData("append", nameof(LinkedRow.Holder))]
    [InlineData("append", nameof(LinkedRow.Notes))]
    [InlineData("rebuild", nameof(LinkedRow.Notes))]
    public async Task FilledNavigation_OfANewStateRow_IsRefusedBeforeTracking(
        string save,
        string navigation
    )
    {
        string connection = await CreateAsync();
        Guid id = Guid.NewGuid();
        if (save == "rebuild")
            await AppendAsync(connection, id, 10);

        await using var database = Open(connection);
        var filling = new LinkedMapping(navigation);
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            save == "append"
                ? StateRowSteps.AppendAsync(database, filling, id, 10, Token)
                : StateRowSteps.RebuildAsync(database, filling, id, Token)
        );

        Assert.Contains($"{nameof(LinkedRow)}.{navigation}", refusal.Message);
        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Fact]
    public async Task ReferenceByKeyAndQueryOnlyCollection_OverAnAppendAndARebuild_StayCorrect()
    {
        string connection = await CreateAsync();
        Guid id = Guid.NewGuid();
        await AppendAsync(connection, id, 10);
        await using (var database = Open(connection))
        {
            database.Add(new Note { LedgerId = id });
            await database.SaveChangesAsync(Token);
        }

        await AppendAsync(connection, id, 5);
        await AssertLinkedAsync(connection, 15);

        await using (var database = Open(connection))
        {
            await database
                .Set<LinkedRow>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.HolderId, 10), Token);
        }

        await AssertLinkedAsync(connection, 10);
        await using (var database = Open(connection))
        {
            await StateRowSteps.RebuildAsync(database, new LinkedMapping(), id, Token);
        }

        await AssertLinkedAsync(connection, 15);
    }

    private async Task AssertLinkedAsync(string connection, int holder)
    {
        await using var database = Open(connection);
        var row = await database
            .Set<LinkedRow>()
            .Include(item => item.Holder)
            .Include(item => item.Notes)
            .SingleAsync(Token);
        Assert.Equal((2, holder), (row.Version, row.Holder!.Id));
        Assert.Single(row.Notes);
    }

    // A new database with the two holders that the amounts 10 and 15 refer to.
    private async Task<string> CreateAsync()
    {
        string connection = await _provider.CreateDatabaseAsync(Token);
        await using var database = Open(connection);
        await database.Database.EnsureCreatedAsync(Token);
        database.AddRange(new Holder { Id = 10 }, new Holder { Id = 15 });
        await database.SaveChangesAsync(Token);
        return connection;
    }

    private async Task AppendAsync(string connection, Guid id, int amount)
    {
        await using var database = Open(connection);
        await StateRowSteps.AppendAsync(database, new LinkedMapping(), id, amount, Token);
    }

    private LinkedDatabase Open(string connection) =>
        new(
            _provider.Use(new DbContextOptionsBuilder<LinkedDatabase>(), connection).Options,
            _provider
        );

    private sealed class Detail
    {
        public int Amount { get; set; }
    }

    private sealed class OwnedRow : IInlineStateRecord
    {
        public Guid LedgerId { get; set; }
        public long Version { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public Detail? Detail { get; set; }
    }

    private sealed class OwnedDatabase(DbContextOptions<OwnedDatabase> options, bool json)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LedgerStream>().HasKey(row => row.Id);
            var state = modelBuilder.Entity<OwnedRow>();
            state.HasKey(row => row.LedgerId);
            state.HasOne<LedgerStream>().WithMany().HasForeignKey(row => row.LedgerId);
            state.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
            state.OwnsOne(
                row => row.Detail,
                detail =>
                {
                    if (json)
                        detail.ToJson();
                }
            );
        }
    }

    private sealed class Holder
    {
        public int Id { get; set; }
    }

    private sealed class Note
    {
        public int Id { get; set; }
        public Guid LedgerId { get; set; }
    }

    private sealed class Label
    {
        public int Id { get; set; }
        public List<LinkedRow> Rows { get; set; } = [];
    }

    // The aggregate's amount is the holder's key.
    private sealed class LinkedRow : IInlineStateRecord
    {
        public Guid LedgerId { get; set; }
        public long Version { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public int HolderId { get; set; }
        public Holder? Holder { get; set; }
        public List<Note> Notes { get; set; } = [];
    }

    private sealed class LinkedDatabase(
        DbContextOptions<LinkedDatabase> options,
        TestDatabase provider
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureEventSourcingStorage<LedgerStream, StoredEventRecord>();
            provider.MapJson(modelBuilder.Entity<StoredEventRecord>().Property(row => row.Payload));
            var state = modelBuilder.Entity<LinkedRow>();
            state.HasKey(row => row.LedgerId);
            state.HasOne<LedgerStream>().WithMany().HasForeignKey(row => row.LedgerId);
            state.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
            state.HasOne(row => row.Holder).WithMany().HasForeignKey(row => row.HolderId);
            state.HasMany(row => row.Notes).WithOne().HasForeignKey(note => note.LedgerId);
            // EF gives the state row a navigation without a member for this one.
            modelBuilder.Entity<Label>().HasMany(label => label.Rows).WithMany();
        }
    }

    // Fills the named navigation, as a mapping should not.
    private sealed class LinkedMapping(string? filled = null)
        : AggregateStateMapping<Ledger, LinkedRow>
    {
        public override Ledger ToAggregate(LinkedRow stateRow) =>
            new(stateRow.LedgerId, stateRow.Version, new(stateRow.HolderId));

        public override LinkedRow ToRow(Ledger aggregate)
        {
            var row = new LinkedRow { HolderId = aggregate.State!.Amount };
            if (filled == nameof(LinkedRow.Holder))
                row.Holder = new() { Id = 20 };

            if (filled == nameof(LinkedRow.Notes))
                row.Notes.Add(new());

            return row;
        }
    }
}
