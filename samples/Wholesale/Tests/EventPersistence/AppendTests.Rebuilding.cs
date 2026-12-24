using Gloaming.Events.Serialization;
using Gloaming.EventSourcing;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Samples.Wholesale.Tests.Scenarios.EventPersistence;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.EventPersistence;

// Composes: EventSourcing rebuild, Events serialization and Tenancy.
// Protects: the Inventory rebuild command.
public sealed partial class AppendTests
{
    [Fact]
    public async Task Rebuild_OfHealthyStock_KeepsHistoryAndFindsNothingFromAnotherOrganization()
    {
        string connection = await SeedAsync();
        await using var provider = RebuildProvider(connection);
        await using (var foreign = Scope(provider, Beta))
        {
            var database = Context(foreign);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Null(await RebuildAsync(foreign));
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await using (var repair = Scope(provider, Alpha))
        {
            var database = Context(repair);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Rebuilt(await RebuildAsync(repair));
            await transaction.RollbackAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        await using var fresh = Scope(provider, Alpha);
        var freshDatabase = Context(fresh);
        await using var freshTransaction = await freshDatabase.Database.BeginTransactionAsync(
            Token
        );
        Rebuilt(await RebuildAsync(fresh));
        await freshTransaction.CommitAsync(Token);
        Assert.Equal(3, await EventCountAsync(connection));
    }

    [Fact]
    public async Task Rebuild_BeforeItsCommit_DoesNotBlockTheSameIdInAnotherOrganization()
    {
        string connection = await SeedAsync();
        await using var provider = RebuildProvider(connection);
        await using var repair = Scope(provider, Alpha);
        var database = Context(repair);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Rebuilt(await RebuildAsync(repair));
        await using var other = Scope(provider, Beta);
        var otherDatabase = Context(other);
        await using var otherTransaction = await otherDatabase.Database.BeginTransactionAsync(
            Token
        );
        Assert.Equal(
            (1, 0m),
            Proposed(await CreateAsync(other).WaitAsync(TimeSpan.FromSeconds(5), Token))
        );
        await otherDatabase.SaveChangesAsync(Token);
        await otherTransaction.CommitAsync(Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await AssertReadAsync(provider, (1, 0m), Beta);
        await AssertReadAsync(provider, (3, 5m));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebuild_OfAnUnreadableOrImpossibleHistory_IsRejectedWithoutTracking(
        bool invalidSequence
    )
    {
        string connection = await SeedAsync();
        string table = $"{Schema}.events";
        await Sql.ExecuteAsync(
            connection,
            invalidSequence
                ? $"UPDATE {table} AS target SET event_name = source.event_name, schema_version = source.schema_version, payload = source.payload FROM {table} AS source WHERE target.stream_version = 1 AND source.stream_version = 2"
                : $"UPDATE {table} SET schema_version = 999 WHERE stream_version = 1",
            Token
        );
        await using var provider = RebuildProvider(connection);
        await using var repair = Scope(provider, Alpha);
        var database = Context(repair);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (invalidSequence)
            await Assert.ThrowsAsync<InvalidOperationException>(() => RebuildAsync(repair));
        else
            await Assert.ThrowsAsync<EventDecodingException>(() => RebuildAsync(repair));
        Assert.Empty(database.ChangeTracker.Entries());
        await transaction.RollbackAsync(Token);
        await using var read = Scope(provider, Alpha);
        Assert.Equal((3, 5m), await CurrentAsync(read));
        Assert.Equal(3, await EventCountAsync(connection));
    }

    [Fact]
    public async Task Rebuild_OfAHistoryThatReservesMoreThanWasAvailable_RestoresThatReservation()
    {
        string connection = await SeedAsync();
        // Today's reservation rule refuses 100 of the 2 available, but the fact already happened.
        await Sql.ExecuteAsync(
            connection,
            $$"""UPDATE {{Schema}}.events SET event_name = 'inventory.stock-position.reserved', schema_version = 1, payload = '{"reservationId":"e5220000-0000-0000-0000-000000000002","quantity":100}' WHERE stream_version = 3""",
            Token
        );
        await using var provider = RebuildProvider(connection);
        await using (var repair = Scope(provider, Alpha))
        {
            var database = Context(repair);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(3, Rebuilt(await RebuildAsync(repair)).Version);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(
            100m,
            await Sql.ScalarAsync<decimal>(
                connection,
                $"SELECT (state->'state'->>'reserved')::numeric FROM {Schema}.stock_position_current",
                Token
            )
        );
        await using var read = Scope(provider, Alpha);
        var history = await read
            .ServiceProvider.GetRequiredService<StockPositionHistoryReader>()
            .ReadCurrentAsync(Id, Token);
        Assert.Equal((2m, 100m), (history!.OnHand, history.Reserved));
    }

    private static ServiceProvider RebuildProvider(string connection)
    {
        var services = DemoComposition.CreateServices(connection);
        services.AddStockPositionRebuilding();
        services.AddScoped<TestClock>();
        services.AddScoped<TimeProvider>(provider => provider.GetRequiredService<TestClock>());
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static async Task<AggregateRebuildResult?> RebuildAsync(AsyncServiceScope scope) =>
        await scope
            .ServiceProvider.GetRequiredService<IAggregateRebuilder<StockPositionAggregate>>()
            .RebuildAsync(Id, Token);

    private static (long Version, DateTimeOffset RecordedAt) Rebuilt(
        AggregateRebuildResult? result
    ) =>
        result is null
            ? throw new InvalidOperationException("Expected a saved rebuild.")
            : (result.Version, result.RecordedAt);
}
