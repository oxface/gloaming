using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// Container registration of the EF event store. No context opens a connection.
public sealed class RegistrationTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    [Fact]
    public void AggregateRoles_ForTwoAggregates_ResolveScopedImplementationsWithTypedContexts()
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
    public void RepeatRegistration_WithAClockOverrideBeforeOrAfter_IsRefusedAndKeepsTheClock(
        bool overrideAfter
    )
    {
        var services = Services();
        var clock = new Clock();
        if (!overrideAfter)
            services.AddSingleton<TimeProvider>(clock);
        services.AddEventStore<Ledger, LedgerRegistrationStore>();
        int count = services.Count;
        Assert.Throws<InvalidOperationException>(() =>
            services.AddEventStore<Ledger, LedgerRegistrationStore>()
        );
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

    [Fact]
    public void StoreOrRebuilder_RegisteredAgainWithAnotherType_IsRefusedNamingTheAggregate()
    {
        var services = Services();
        services
            .AddEventStore<Ledger, LedgerRegistrationStore>()
            .AddAggregateRebuilder<Ledger, LedgerRegistrationRebuilder>();
        var registered = services.ToArray();

        foreach (
            var repeated in new Action[]
            {
                () => services.AddEventStore<Ledger, OtherLedgerStore>(),
                () => services.AddAggregateRebuilder<Ledger, ReaderRegistrationRebuilder>(),
            }
        )
        {
            var refusal = Assert.Throws<InvalidOperationException>(repeated);
            Assert.Contains(typeof(Ledger).FullName!, refusal.Message);
            Assert.Equal(registered, services);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoreOrRebuilder_RegisteredAlone_DoesNotRegisterTheOther(bool maintenance)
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
    public void ScopedHistoryReader_InARebuilderWithoutAStore_IsInjectedPerScope()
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

    private ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddDbContext<LedgerDatabase>(options =>
            options.UseLedger(_provider, _provider.UnreachableConnection)
        );
        services.AddDbContext<OtherDatabase>(options =>
            _provider.Use(options, _provider.UnreachableConnection)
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

    private sealed class OtherAggregate;

    private sealed class OtherDatabase(DbContextOptions<OtherDatabase> options)
        : DbContext(options);

    private sealed class LedgerRegistrationStore(LedgerDatabase database, TimeProvider clock)
        : RegistrationStore<Ledger>(database, clock);

    private sealed class OtherLedgerStore(LedgerDatabase database, TimeProvider clock)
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
