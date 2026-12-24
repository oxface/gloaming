using Gloaming.Events.History;
using Gloaming.EventSourcing;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Samples.Wholesale.Tests.Scenarios.EventPersistence;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.EventPersistence;

// Composes: EventSourcing, Events and Tenancy.
// Protects: Inventory stock commands and conflict classification.
public sealed partial class AppendTests(PostgreSqlFixture postgres)
{
    private const string Alpha = "append-alpha";
    private const string Beta = "append-beta";
    private static readonly Guid Id = Guid.Parse("e5220000-0000-0000-0000-000000000001");
    private static readonly decimal[] InitialBatch = [2m, 3m];
    private static readonly decimal[] WinningBatch = [7m, 8m];
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateTimeOffset Opened => FixtureHistories.OpenedAt;
    private static DateTimeOffset Changed => FixtureHistories.FirstChangeAt;

    [Fact]
    public async Task StockCommand_InTheCallerTransaction_IsVisibleToOtherScopesOnlyAfterCommit()
    {
        string connection = await DatabaseAsync();
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((1, 0m), Proposed(await CreateAsync(write)));
            await AssertReadAsync(provider, null);
            await database.SaveChangesAsync(Token);
            await AssertReadAsync(provider, null);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (1, 0m));
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((3, 5m), Proposed(await AppendAsync(write, 1, InitialBatch)));
            await AssertReadAsync(provider, (1, 0m));
            await database.SaveChangesAsync(Token);
            await AssertReadAsync(provider, (1, 0m));
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        Assert.Equal(3, await EventCountAsync(connection));
    }

    [Fact]
    public async Task StockReceipt_OnANewPositionBeforeItsFirstAppend_IsStoredWithTheOpening()
    {
        string connection = await DatabaseAsync();
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            var store = write
                .ServiceProvider.WithClock(Opened)
                .GetRequiredService<IEventStore<StockPositionAggregate>>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Null(await store.GetForWritingAsync(Id, 0, Token));
            var position = StockPositionAggregate.Create(
                new OpenStockPosition(Id, Guid.NewGuid(), Guid.NewGuid(), "EA", 0)
            );
            position.Receive([new StockReceipt(5)]);
            await store.AppendAsync(position, Token);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (2, 5m));
        Assert.Equal(2, await EventCountAsync(connection));
    }

    [Fact]
    public async Task StockCommand_AtAWrongVersionOrOrganization_LeavesTheOwnersHistoryUnchanged()
    {
        string connection = await SeedAsync();
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal("conflict", Status(await CreateAsync(write)));
            Assert.Equal("conflict", Status(await AppendAsync(write, 2, InitialBatch)));
            Assert.Equal("conflict", Status(await AppendAsync(write, 4, InitialBatch)));
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await using (var write = Scope(provider, Beta))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal("not-found", Status(await AppendAsync(write, 3, InitialBatch)));
            Assert.Equal((1, 0m), Proposed(await CreateAsync(write)));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        await AssertReadAsync(provider, (1, 0m), Beta);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("tenantless")]
    [InlineData("transaction")]
    [InlineData("empty")]
    [InlineData("quantity")]
    [InlineData("negative-version")]
    [InlineData("creation-version")]
    public async Task StockCommand_WithAnInvalidContextOrInput_IsRejectedWithoutTracking(
        string fault
    )
    {
        string connection = await SeedAsync();
        await using var provider = Provider(connection);
        await using var write = fault is "missing" or "tenantless"
            ? provider.CreateAsyncScope()
            : Scope(provider, Alpha);
        if (fault == "tenantless")
            write
                .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                .Initialize(TenantContext.Tenantless());
        var database = Context(write);
        await using var transaction =
            fault == "transaction" ? null : await database.Database.BeginTransactionAsync(Token);
        Task<StockPositionChangeResult> action() =>
            fault == "creation-version"
                ? CreateAsync(write, expected: 1)
                : AppendAsync(
                    write,
                    fault == "negative-version" ? -1 : 3,
                    fault == "empty" ? []
                        : fault == "quantity" ? [0]
                        : InitialBatch
                );
        if (fault == "tenantless")
            await Assert.ThrowsAsync<TenantRequiredException>(action);
        else if (fault is "missing" or "transaction")
            await Assert.ThrowsAsync<InvalidOperationException>(action);
        else
            await Assert.ThrowsAnyAsync<ArgumentException>(action);
        Assert.Empty(database.ChangeTracker.Entries());
        await AssertReadAsync(provider, (3, 5m));
    }

    [Fact]
    public async Task EventBatch_ClaimingAStoredStreamVersion_FailsOnSaveAsAConflictAndStoresNoEvent()
    {
        string connection = await SeedAsync();
        // Every new event claims a stored position.
        await Sql.ExecuteAsync(
            connection,
            $"CREATE FUNCTION {Schema}.test_fault() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN NEW.stream_version := 3; RETURN NEW; END'; CREATE TRIGGER test_fault BEFORE INSERT ON {Schema}.events FOR EACH ROW EXECUTE FUNCTION {Schema}.test_fault()",
            Token
        );
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await AppendAsync(write, 3, WinningBatch));
            var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                database.SaveChangesAsync(Token)
            );
            Assert.True(IsConflict(failure));
            Assert.Equal(
                PostgresErrorCodes.UniqueViolation,
                Assert.IsType<PostgresException>(failure.InnerException).SqlState
            );
            await transaction.RollbackAsync(CancellationToken.None);
        }

        await AssertReadAsync(provider, (3, 5m));
        Assert.Equal(3, await EventCountAsync(connection));
        await Sql.ExecuteAsync(
            connection,
            $"DROP TRIGGER test_fault ON {Schema}.events; DROP FUNCTION {Schema}.test_fault()",
            Token
        );
        await using var fresh = Scope(provider, Alpha);
        var freshDatabase = Context(fresh);
        await using var freshTransaction = await freshDatabase.Database.BeginTransactionAsync(
            Token
        );
        Proposed(await AppendAsync(fresh, 3, WinningBatch));
        await freshDatabase.SaveChangesAsync(Token);
        await freshTransaction.CommitAsync(Token);
        await AssertReadAsync(provider, (5, 20m));
    }

    [Fact]
    public async Task StockHistory_WithAMissingEvent_FailsOnlyTheHistoryRead()
    {
        string connection = await SeedAsync();
        await Sql.ExecuteAsync(
            connection,
            $"DELETE FROM {Schema}.events WHERE stream_version = 2",
            Token
        );
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await AppendAsync(write, 3, WinningBatch));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = Scope(provider, Alpha);
        Assert.Equal((5, 20m), await CurrentAsync(read));
        await Assert.ThrowsAsync<EventHistoryException>(async () =>
        {
            await read
                .ServiceProvider.GetRequiredService<StockPositionHistoryReader>()
                .ReadCurrentAsync(Id, Token);
        });
        Assert.Equal(4, await EventCountAsync(connection));
    }

    private async Task<string> DatabaseAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var provider = Provider(connection);
        await using var setup = provider.CreateAsyncScope();
        await setup
            .ServiceProvider.GetRequiredService<InventoryDbContext>()
            .Database.MigrateAsync(Token);
        return connection;
    }

    private async Task<string> SeedAsync()
    {
        string connection = await DatabaseAsync();
        await using var provider = Provider(connection);
        await using (var create = Scope(provider, Alpha))
        {
            var database = Context(create);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await CreateAsync(create));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var append = Scope(provider, Alpha))
        {
            var database = Context(append);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Proposed(await AppendAsync(append, 1, InitialBatch));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        return connection;
    }

    private static ServiceProvider Provider(string connection, QueryObservation? observation = null)
    {
        var services = DemoComposition.CreateServices(connection);
        services.AddScoped<TestClock>();
        services.AddScoped<TimeProvider>(provider => provider.GetRequiredService<TestClock>());
        if (observation is not null)
        {
            services.AddDbContext<InventoryDbContext>(options =>
                options.AddInterceptors(observation)
            );
        }

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static AsyncServiceScope Scope(ServiceProvider provider, string owner)
    {
        var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(owner)));
        return scope;
    }

    private static InventoryDbContext Context(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<InventoryDbContext>();

    private const string Schema = "inventory";

    private static bool IsConflict(DbUpdateException failure) =>
        EventStreamConflicts.IsStreamConflict(failure);

    private static async Task<StockPositionChangeResult> CreateAsync(
        AsyncServiceScope scope,
        Guid? id = null,
        long expected = 0
    )
    {
        Guid streamId = id ?? Id;
        return await scope
            .ServiceProvider.WithClock(Opened)
            .GetRequiredService<IStockPositionCommands>()
            .OpenAsync(
                new OpenStockPosition(
                    streamId,
                    Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    Guid.Parse("22222222-2222-2222-2222-222222222222"),
                    "EA",
                    expected
                ),
                Token
            );
    }

    private static async Task<StockPositionChangeResult> AppendAsync(
        AsyncServiceScope scope,
        long expected,
        decimal[] quantities,
        DateTimeOffset? time = null
    )
    {
        return await scope
            .ServiceProvider.WithClock(time ?? Changed)
            .GetRequiredService<IStockPositionCommands>()
            .ReceiveAsync(
                new ReceiveStock(
                    Id,
                    expected,
                    quantities.Select(quantity => new StockReceipt(quantity)).ToArray()
                ),
                Token
            );
    }

    private static (long Version, decimal Amount) Proposed(StockPositionChangeResult result) =>
        result switch
        {
            StockPositionChangeResult.Changed staged => (
                staged.Proposed.Version,
                staged.Proposed.OnHand
            ),
            _ => throw new InvalidOperationException("Expected a staged business proposal."),
        };

    private static string Status(StockPositionChangeResult result) =>
        result switch
        {
            StockPositionChangeResult.NotFound => "not-found",
            StockPositionChangeResult.Conflict => "conflict",
            _ => throw new InvalidOperationException("Expected a preflight rejection."),
        };

    private static async Task AssertReadAsync(
        ServiceProvider provider,
        (long Version, decimal Amount)? expected,
        string owner = Alpha,
        Guid? id = null
    )
    {
        await using var read = Scope(provider, owner);
        Guid streamId = id ?? Id;
        var state = await read
            .ServiceProvider.GetRequiredService<StockPositionHistoryReader>()
            .ReadCurrentAsync(streamId, Token);
        (long Version, decimal Amount)? actual = state is null
            ? null
            : (state.Version, state.OnHand);
        Assert.Equal(expected, actual);
        Assert.Equal(expected, await CurrentAsync(read, streamId));
    }

    private static Task<long> EventCountAsync(string connection) =>
        Sql.CountAsync(
            connection,
            $"SELECT count(*) FROM {Schema}.events WHERE organization_key = @owner",
            Token,
            new NpgsqlParameter("owner", Alpha)
        );

    private static Task FaultAsync(string connection, string fault)
    {
        string schema = Schema;
        string statement = fault switch
        {
            "current" =>
                $"ALTER TABLE {schema}.{CurrentTable} ADD CONSTRAINT test_view_fault CHECK (version <= 3)",
            "header" =>
                $"ALTER TABLE {schema}.event_streams ADD CONSTRAINT test_header_fault CHECK (version <= 3)",
            "later-event" =>
                $"ALTER TABLE {schema}.events ADD CONSTRAINT test_event_fault CHECK (stream_version <> 5)",
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };
        return Sql.ExecuteAsync(connection, statement, Token);
    }
}
