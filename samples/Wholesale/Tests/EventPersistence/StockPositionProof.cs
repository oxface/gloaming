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

// One stock position of two Organizations on a migrated database of its own, with the operations
// and reads that the stock tests share.
internal static class StockPositionProof
{
    internal const string Alpha = "append-alpha";
    internal const string Beta = "append-beta";
    internal const string Schema = "inventory";
    internal const string CurrentTable = "stock_position_current";
    internal static readonly Guid Id = Guid.Parse("e5220000-0000-0000-0000-000000000001");
    internal static readonly decimal[] InitialBatch = [2m, 3m];
    internal static readonly decimal[] WinningBatch = [7m, 8m];
    internal static CancellationToken Token => TestContext.Current.CancellationToken;
    internal static DateTimeOffset Opened => FixtureHistories.OpenedAt;
    internal static DateTimeOffset Changed => FixtureHistories.FirstChangeAt;

    internal static async Task<string> DatabaseAsync(PostgreSqlFixture postgres)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var provider = Provider(connection);
        await using var setup = provider.CreateAsyncScope();
        await setup
            .ServiceProvider.GetRequiredService<InventoryDbContext>()
            .Database.MigrateAsync(Token);
        return connection;
    }

    internal static async Task<string> SeedAsync(PostgreSqlFixture postgres)
    {
        string connection = await DatabaseAsync(postgres);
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

    internal static ServiceProvider Provider(
        string connection,
        QueryObservation? observation = null
    )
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

    internal static ServiceProvider RebuildProvider(string connection)
    {
        var services = DemoComposition.CreateServices(connection);
        services.AddStockPositionRebuilding();
        services.AddScoped<TestClock>();
        services.AddScoped<TimeProvider>(provider => provider.GetRequiredService<TestClock>());
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    internal static AsyncServiceScope Scope(ServiceProvider provider, string owner)
    {
        var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(owner)));
        return scope;
    }

    internal static InventoryDbContext Context(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<InventoryDbContext>();

    internal static bool IsConflict(DbUpdateException failure) =>
        EventStreamConflicts.IsStreamConflict(failure);

    internal static async Task<StockPositionChangeResult> CreateAsync(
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

    internal static async Task<StockPositionChangeResult> AppendAsync(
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

    internal static async Task CommitBatchAsync(
        ServiceProvider provider,
        long expected,
        decimal[] batch
    )
    {
        await using var scope = Scope(provider, Alpha);
        var database = Context(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Proposed(await AppendAsync(scope, expected, batch));
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    internal static async Task<AggregateRebuildResult?> RebuildAsync(AsyncServiceScope scope) =>
        await scope
            .ServiceProvider.GetRequiredService<IAggregateRebuilder<StockPositionAggregate>>()
            .RebuildAsync(Id, Token);

    internal static (long Version, decimal Amount) Proposed(StockPositionChangeResult result) =>
        result switch
        {
            StockPositionChangeResult.Changed staged => (
                staged.Proposed.Version,
                staged.Proposed.OnHand
            ),
            _ => throw new InvalidOperationException("Expected a staged business proposal."),
        };

    internal static string Status(StockPositionChangeResult result) =>
        result switch
        {
            StockPositionChangeResult.NotFound => "not-found",
            StockPositionChangeResult.Conflict => "conflict",
            _ => throw new InvalidOperationException("Expected a preflight rejection."),
        };

    internal static (long Version, DateTimeOffset RecordedAt) Rebuilt(
        AggregateRebuildResult? result
    ) =>
        result is null
            ? throw new InvalidOperationException("Expected a saved rebuild.")
            : (result.Version, result.RecordedAt);

    internal static async Task AssertReadAsync(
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

    internal static async Task<(long Version, decimal Amount)?> CurrentAsync(
        AsyncServiceScope scope,
        Guid? id = null
    )
    {
        var current = await scope
            .ServiceProvider.GetRequiredService<IStockPositionQueries>()
            .ReadCurrentAsync(id ?? Id, Token);
        return current is null ? null : (current.Version, current.OnHand);
    }

    internal static Task<long> EventCountAsync(string connection) =>
        Sql.CountAsync(
            connection,
            $"SELECT count(*) FROM {Schema}.events WHERE organization_key = @owner",
            Token,
            new NpgsqlParameter("owner", Alpha)
        );
}
