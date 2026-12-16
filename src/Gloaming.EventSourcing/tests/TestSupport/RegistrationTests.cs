using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

public abstract class RegistrationTests(TestDatabase provider)
{
    [Fact]
    public void AggregateRolesUseSeparateScopedImplementationsAndTypedContexts()
    {
        var services = Services();
        services
            .AddEventStore<Ledger, LedgerRegistrationStore>()
            .AddAggregateRebuilder<Ledger, LedgerRegistrationRebuilder>();
        services
            .AddEventStore<OtherAggregate, OtherStore>()
            .AddAggregateRebuilder<OtherAggregate, OtherRebuilder>();
        using var container = services.BuildServiceProvider(validateScopes: true);
        using var first = container.CreateScope();
        using var second = container.CreateScope();
        var ledger = first.ServiceProvider.GetRequiredService<LedgerRegistrationStore>();
        Assert.Same(ledger, first.ServiceProvider.GetRequiredService<IEventStore<Ledger>>());
        Assert.Same(
            first.ServiceProvider.GetRequiredService<LedgerRegistrationRebuilder>(),
            first.ServiceProvider.GetRequiredService<IAggregateRebuilder<Ledger>>()
        );
        Assert.Same(ledger.Database, first.ServiceProvider.GetRequiredService<LedgerDatabase>());
        Assert.Same(TimeProvider.System, ledger.Clock);
        Assert.NotSame(ledger, second.ServiceProvider.GetRequiredService<IEventStore<Ledger>>());
        var other = first.ServiceProvider.GetRequiredService<OtherStore>();
        Assert.Same(other, first.ServiceProvider.GetRequiredService<IEventStore<OtherAggregate>>());
        Assert.Same(
            first.ServiceProvider.GetRequiredService<OtherRebuilder>(),
            first.ServiceProvider.GetRequiredService<IAggregateRebuilder<OtherAggregate>>()
        );
        Assert.Same(other.Database, first.ServiceProvider.GetRequiredService<OtherDatabase>());
        Assert.NotSame(ledger.Database, other.Database);
        Assert.Null(first.ServiceProvider.GetService<DbContext>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatRegistrationPreservesClockOverrides(bool overrideAfter)
    {
        var services = Services();
        var clock = new Clock();
        if (!overrideAfter)
            services.AddSingleton<TimeProvider>(clock);
        services.AddEventStore<Ledger, LedgerRegistrationStore>();
        int count = services.Count;
        services.AddEventStore<Ledger, LedgerRegistrationStore>();
        Assert.Equal(count, services.Count);
        if (overrideAfter)
            services.AddSingleton<TimeProvider>(clock);

        using var container = services.BuildServiceProvider(validateScopes: true);
        using var scope = container.CreateScope();
        Assert.Same(
            clock,
            scope.ServiceProvider.GetRequiredService<LedgerRegistrationStore>().Clock
        );
        Assert.Single(scope.ServiceProvider.GetServices<IEventStore<Ledger>>());
        Assert.Empty(scope.ServiceProvider.GetServices<IAggregateRebuilder<Ledger>>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WritingAndMaintenanceCanBeRegisteredIndependently(bool maintenance)
    {
        var services = Services();
        if (maintenance)
            services.AddAggregateRebuilder<Ledger, LedgerRegistrationRebuilder>();
        else
            services.AddEventStore<Ledger, LedgerRegistrationStore>();

        using var container = services.BuildServiceProvider(validateScopes: true);
        using var scope = container.CreateScope();
        Assert.Equal(
            maintenance,
            scope.ServiceProvider.GetService<IAggregateRebuilder<Ledger>>() is not null
        );
        Assert.Equal(
            !maintenance,
            scope.ServiceProvider.GetService<IEventStore<Ledger>>() is not null
        );
    }

    [Fact]
    public void MaintenanceCanInjectAScopedHistoryReaderWithoutRegisteringWriting()
    {
        var services = Services();
        services.AddScoped<LedgerHistoryReader>();
        services.AddScoped<IEventHistoryReader<Movement, LedgerStream>>(scope =>
            scope.GetRequiredService<LedgerHistoryReader>()
        );
        services.AddAggregateRebuilder<Ledger, ReaderRegistrationRebuilder>();
        using var container = services.BuildServiceProvider(validateScopes: true);
        using var first = container.CreateScope();
        using var second = container.CreateScope();
        var rebuilder = first.ServiceProvider.GetRequiredService<ReaderRegistrationRebuilder>();

        Assert.Same(first.ServiceProvider.GetRequiredService<LedgerDatabase>(), rebuilder.Database);
        Assert.Same(
            first.ServiceProvider.GetRequiredService<LedgerHistoryReader>(),
            rebuilder.Reader
        );
        Assert.NotSame(
            rebuilder.Reader,
            second.ServiceProvider.GetRequiredService<IEventHistoryReader<Movement, LedgerStream>>()
        );
        Assert.Null(first.ServiceProvider.GetService<IEventStore<Ledger>>());
        Assert.Null(first.ServiceProvider.GetService<DbContext>());
    }

    [Fact]
    public void AFamilyCannotRegisterASecondInlineRow()
    {
        var model = RegisteredLedgerModel();
        var original = Annotations(model.Model);

        var error = Assert.Throws<InvalidOperationException>(() =>
            model.ConfigureRequiredInlineState<LedgerStream, StoredEventRecord, AlternateState>(
                "ledger"
            )
        );

        Assert.Equal("This required inline state is already registered.", error.Message);
        Assert.Equal(original, Annotations(model.Model));
    }

    [Fact]
    public void AnInlineRowCannotServeASecondFamily()
    {
        var model = RegisteredLedgerModel();
        var original = Annotations(model.Model);

        var error = Assert.Throws<InvalidOperationException>(() =>
            model.ConfigureRequiredInlineState<LedgerStream, StoredEventRecord, BalanceRow>("other")
        );

        Assert.Equal(
            "Use a distinct inline row type per registered aggregate family.",
            error.Message
        );
        Assert.Equal(original, Annotations(model.Model));
    }

    // Migration snapshots are generated from the design-time model; runtime checks read the
    // runtime model. Both must carry the same three named strings and nothing positional.
    [Fact]
    public void ARegistrationIsThreeNamedStringsOnTheInlineRowInBothModels()
    {
        using var database = Open(provider, provider.UnreachableConnection);
        (string, string, object?)[] expected =
        [
            (
                nameof(BalanceRow),
                "Gloaming:RequiredInlineStateEvents",
                typeof(StoredEventRecord).FullName
            ),
            (nameof(BalanceRow), "Gloaming:RequiredInlineStateFamily", "ledger"),
            (
                nameof(BalanceRow),
                "Gloaming:RequiredInlineStateStream",
                typeof(LedgerStream).FullName
            ),
        ];

        Assert.Equal(expected, Annotations(database.GetService<IDesignTimeModel>().Model));
        Assert.Equal(expected, Annotations(database.Model));
    }

    [Fact]
    public void StoresAndRebuildersFindTheRegistrationInTheRuntimeModel()
    {
        using var database = Open(provider, provider.UnreachableConnection);

        _ = new ProbeStore<StoredEventRecord, BalanceRow>(
            database,
            "ledger",
            new LedgerStateMapping()
        );
        _ = new ProbeRebuilder<BalanceRow>(database, "ledger", new LedgerStateMapping());
    }

    [Fact]
    public void AStoreRefusesAFamilyEnvelopeOrInlineRowThatIsNotRegistered()
    {
        using var database = Open(provider, provider.UnreachableConnection);
        Action[] stores =
        [
            () =>
                _ = new ProbeStore<StoredEventRecord, BalanceRow>(
                    database,
                    "other",
                    new LedgerStateMapping()
                ),
            () =>
                _ = new ProbeStore<AlternateEnvelope, BalanceRow>(
                    database,
                    "ledger",
                    new LedgerStateMapping()
                ),
            () =>
                _ = new ProbeStore<StoredEventRecord, AlternateState>(
                    database,
                    "ledger",
                    new AlternateStateMapping()
                ),
        ];

        Assert.All(stores, create =>
            Assert.Equal(
                "Register this aggregate state in the native model/save contract.",
                Assert.Throws<InvalidOperationException>(create).Message
            )
        );
    }

    [Fact]
    public void ARebuilderRefusesAFamilyOrInlineRowThatIsNotRegistered()
    {
        using var database = Open(provider, provider.UnreachableConnection);
        Action[] rebuilders =
        [
            () => _ = new ProbeRebuilder<BalanceRow>(database, "other", new LedgerStateMapping()),
            () =>
                _ = new ProbeRebuilder<AlternateState>(
                    database,
                    "ledger",
                    new AlternateStateMapping()
                ),
        ];

        Assert.All(rebuilders, create =>
            Assert.Equal(
                "Register the aggregate state in the native model/save contract.",
                Assert.Throws<InvalidOperationException>(create).Message
            )
        );
    }

    private static ModelBuilder RegisteredLedgerModel()
    {
        var model = new ModelBuilder();
        model.ConfigureEventSourcingStorage<LedgerStream, StoredEventRecord>(
            new() { Schema = "ledger" }
        );
        var balance = model.Entity<BalanceRow>();
        balance.ToTable("balances", "ledger");
        balance.HasKey(row => row.LedgerId);
        balance.HasOne<LedgerStream>().WithMany().HasForeignKey(row => row.LedgerId);
        balance.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
        var alternate = model.Entity<AlternateState>();
        balance.Property(row => row.RecordedAt);
        alternate.ToTable("alternate", "ledger");
        alternate.HasKey(row => row.StreamId);
        alternate.HasOne<LedgerStream>().WithMany().HasForeignKey(row => row.StreamId);
        alternate.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
        alternate.Property(row => row.RecordedAt);
        model.ConfigureRequiredInlineState<LedgerStream, StoredEventRecord, BalanceRow>("ledger");
        return model;
    }

    private static (string, string, object?)[] Annotations(IReadOnlyModel model) =>
        model
            .GetEntityTypes()
            .SelectMany(entity =>
                entity
                    .GetAnnotations()
                    .Select(annotation => (entity.ClrType.Name, annotation.Name, annotation.Value))
            )
            .Where(annotation =>
                annotation.Item2.StartsWith(
                    "Gloaming:RequiredInlineState",
                    StringComparison.Ordinal
                )
            )
            .ToArray();

    private ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddDbContext<LedgerDatabase>(options =>
            options.UseLedger(provider, provider.UnreachableConnection)
        );
        services.AddDbContext<OtherDatabase>(options =>
            provider.Use(options, provider.UnreachableConnection)
        );
        return services;
    }

    private sealed class ReaderRegistrationRebuilder(
        LedgerDatabase database,
        IEventHistoryReader<Movement, LedgerStream> reader
    )
        : AggregateRebuilder<Ledger, Movement, LedgerStream, BalanceRow>(
            database,
            "ledger",
            new LedgerStateMapping(),
            reader
        )
    {
        public LedgerDatabase Database { get; } = database;
        public IEventHistoryReader<Movement, LedgerStream> Reader { get; } = reader;

        protected override Ledger Rehydrate(LedgerStream stream, IReadOnlyList<Movement> events) =>
            new(stream.Id, stream.Version, Ledger.Fold(events));
    }

    private sealed class Clock : TimeProvider;

    private sealed class AlternateState : IInlineStateRecord
    {
        public Guid StreamId { get; set; }
        public long Version { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
    }

    private sealed class AlternateStateMapping : AggregateStateMapping<Ledger, AlternateState>
    {
        public override Ledger ToAggregate(AlternateState stateRow) =>
            throw new NotSupportedException();

        public override AlternateState ToRow(Ledger aggregate) => throw new NotSupportedException();
    }

    // Construction alone runs the registration lookup; these doubles perform no event I/O.
    private sealed class ProbeStore<TEnvelope, TState>
        : EventStore<Ledger, Movement, LedgerStream, TEnvelope>
        where TEnvelope : class, IStoredEventRecord
        where TState : class, IInlineStateRecord
    {
        internal ProbeStore(
            LedgerDatabase database,
            string family,
            AggregateStateMapping<Ledger, TState> mapping
        )
            : base(database, new ProbeRecords<TEnvelope>(family), TimeProvider.System) =>
            ConfigureInlineState(mapping);

        protected override LedgerStream CreateStream(Guid id) => new();
    }

    private sealed class ProbeRecords<TEnvelope>(string family)
        : EventRecordMapping<Movement, LedgerStream, TEnvelope>
        where TEnvelope : class, IStoredEventRecord
    {
        public override string StreamType => family;

        public override TEnvelope ToRow(Movement @event, LedgerStream observedStream) =>
            throw new NotSupportedException();
    }

    private sealed class AlternateEnvelope : IStoredEventRecord
    {
        public Guid EventId { get; set; }
        public Guid StreamId { get; set; }
        public long StreamVersion { get; set; }
        public string EventName { get; set; } = "";
        public int SchemaVersion { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public JsonElement Payload { get; set; }
    }

    private sealed class ProbeRebuilder<TState>(
        LedgerDatabase database,
        string family,
        AggregateStateMapping<Ledger, TState> mapping
    )
        : AggregateRebuilder<Ledger, Movement, LedgerStream, TState>(
            database,
            family,
            mapping,
            new LedgerHistoryReader(database)
        )
        where TState : class, IInlineStateRecord
    {
        protected override Ledger Rehydrate(LedgerStream stream, IReadOnlyList<Movement> events) =>
            throw new NotSupportedException();
    }

    private sealed class OtherAggregate;

    private sealed class OtherDatabase(DbContextOptions<OtherDatabase> options)
        : DbContext(options);

    private sealed class LedgerRegistrationStore(LedgerDatabase database, TimeProvider clock)
        : RegistrationStore<Ledger>(database, clock);

    private sealed class OtherStore(OtherDatabase database, TimeProvider clock)
        : RegistrationStore<OtherAggregate>(database, clock);

    // The tests exercise container identity and ownership; these doubles perform no event I/O.
    private abstract class RegistrationStore<TAggregate>(DbContext database, TimeProvider clock)
        : IEventStore<TAggregate>
        where TAggregate : class
    {
        public DbContext Database { get; } = database;
        public TimeProvider Clock { get; } = clock;

        public Task<TAggregate?> GetForWritingAsync(
            Guid id,
            long? expectedVersion = null,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<EventAppendResult> AppendAsync(
            TAggregate aggregate,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }

    private sealed class LedgerRegistrationRebuilder(LedgerDatabase database)
        : RegistrationRebuilder<Ledger>(database);

    private sealed class OtherRebuilder(OtherDatabase database)
        : RegistrationRebuilder<OtherAggregate>(database);

    private abstract class RegistrationRebuilder<TAggregate>(DbContext database)
        : IAggregateRebuilder<TAggregate>
        where TAggregate : class
    {
        public DbContext Database { get; } = database;

        public Task<AggregateRebuildResult?> RebuildAsync(
            Guid id,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }
}
