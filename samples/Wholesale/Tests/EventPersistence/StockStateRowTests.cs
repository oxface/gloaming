using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Samples.Wholesale.Tests.EventPersistence.StockPositionProof;

namespace Gloaming.Samples.Wholesale.Tests.EventPersistence;

// Composes: EventSourcing inline state with the EntityFrameworkCore save coordinator's Tenancy and
// Auditing validators.
// Protects: what a stock command and the current query accept as the stored stock position.
public sealed class StockStateRowTests(PostgreSqlFixture postgres)
{
    // The current query reads the state row alone, so it shows what is stored; only a command
    // compares the row with its stream. Neither repairs it.
    [Theory]
    [InlineData("missing", null)]
    [InlineData("behind", 2L)]
    [InlineData("timestamp", 3L)]
    public async Task StateRow_MissingOrMismatched_IsRejectedByAReceiptAndShownByTheCurrentQuery(
        string damage,
        long? shown
    )
    {
        string connection = await SeedAsync(postgres);
        string table = CurrentTable;
        string target = $"{Schema}.{table}";
        await Sql.ExecuteAsync(
            connection,
            damage switch
            {
                "missing" => $"DELETE FROM {target}",
                "behind" => $"UPDATE {target} SET version = 2",
                "timestamp" =>
                    $"UPDATE {target} SET recorded_at = recorded_at - interval '1 second'",
                _ => throw new ArgumentOutOfRangeException(nameof(damage)),
            },
            Token
        );
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                AppendAsync(write, 3, WinningBatch)
            );
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await using var read = Scope(provider, Alpha);
        (long Version, decimal Amount)? stored = shown is { } version ? (version, 5m) : null;
        Assert.Equal(stored, await CurrentAsync(read));
        Assert.Equal(3, await EventCountAsync(connection));
        if (damage == "missing")
        {
            await using var sql = new NpgsqlConnection(connection);
            await sql.OpenAsync(Token);
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {target}", sql);
            Assert.Equal(0L, await count.ExecuteScalarAsync(Token));
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("stock-item")]
    [InlineData("stocking-location")]
    [InlineData("base-unit")]
    public async Task StateRow_HoldingNoValidStockPosition_IsRejectedAsCorrupt(string damage)
    {
        string connection = await SeedAsync(postgres);
        const string emptyId = "'\"00000000-0000-0000-0000-000000000000\"'";
        string state = damage switch
        {
            "null" => "'null'::jsonb",
            "stock-item" => $"jsonb_set(state, '{{state,stockItemId}}', {emptyId})",
            "stocking-location" => $"jsonb_set(state, '{{state,stockingLocationId}}', {emptyId})",
            "base-unit" => "jsonb_set(state, '{state,baseUnitCode}', '\"\"')",
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
        await Sql.ExecuteAsync(
            connection,
            $"UPDATE {Schema}.{CurrentTable} SET state = {state}",
            Token
        );
        await using var provider = Provider(connection);
        await using var scope = Scope(provider, Alpha);
        await Assert.ThrowsAsync<InvalidDataException>(() => CurrentAsync(scope));
        var database = Context(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => AppendAsync(scope, 3, WinningBatch));
        Assert.Empty(database.ChangeTracker.Entries());
    }

    // On each reader of the state row: another number, none, and another number on a state that
    // does not read, where the number must decide. 0 is never current: numbering starts at 1.
    [Theory]
    [InlineData("jsonb_set(state, '{definition}', '0')")]
    [InlineData("state - 'definition'")]
    [InlineData("""'{"definition":0,"state":{}}'::jsonb""")]
    public async Task StateDefinition_OtherThanTheCurrentNumber_IsRejectedByAReceiptUntilRegenerated(
        string body
    )
    {
        string connection = await SeedAsync(postgres);
        await Sql.ExecuteAsync(
            connection,
            $"UPDATE {Schema}.{CurrentTable} SET state = {body}",
            Token
        );
        await using var provider = RebuildProvider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                AppendAsync(write, 3, WinningBatch)
            );
            Assert.Empty(database.ChangeTracker.Entries());
        }

        Assert.Equal(3, await EventCountAsync(connection));
        var regenerated = await StockPositionMaintenance.RegenerateAsync(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Alpha,
            Id,
            new AggregateRegenerationOptions(),
            Token
        );
        Assert.Equal(AggregateRegenerationStatus.Completed, regenerated.Status);
        Assert.Equal(
            StockPositionAggregate.StateDefinition,
            await Sql.ScalarAsync<int>(
                connection,
                $"SELECT (state->>'definition')::int FROM {Schema}.{CurrentTable}",
                Token
            )
        );
        await CommitBatchAsync(provider, 3, WinningBatch);
        await AssertReadAsync(provider, (5, 20m));
    }

    [Theory]
    [InlineData("jsonb_set(state, '{definition}', '0')")]
    [InlineData("state - 'definition'")]
    [InlineData("""'{"definition":0,"state":{}}'::jsonb""")]
    public async Task StateDefinition_OtherThanTheCurrentNumber_IsRejectedByTheCurrentQuery(
        string body
    )
    {
        string connection = await SeedAsync(postgres);
        await Sql.ExecuteAsync(
            connection,
            $"UPDATE {Schema}.{CurrentTable} SET state = {body}",
            Token
        );
        await using var provider = Provider(connection);
        await using var scope = Scope(provider, Alpha);
        await Assert.ThrowsAsync<InvalidDataException>(() => CurrentAsync(scope));
    }

    [Fact]
    public async Task StockReceipt_WithTheStateRowAlreadyTracked_IsRejectedAndStagesNothing()
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var model = database
                .Model.GetEntityTypes()
                .Single(type => type.GetTableName() == ("stock_position_current"));
            var tracked = await database.FindAsync(model.ClrType, [Alpha, Id], Token);
            Assert.NotNull(tracked);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AppendAsync(write, 3, WinningBatch)
            );
            var entry = Assert.Single(database.ChangeTracker.Entries());
            Assert.Same(tracked, entry.Entity);
            Assert.Equal(EntityState.Unchanged, entry.State);
            Assert.Equal(3L, entry.Property("Version").CurrentValue);
            await transaction.RollbackAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        Assert.Equal(3, await EventCountAsync(connection));
    }

    [Fact]
    public async Task CurrentQuery_WithAnAppendCommittedJustBeforeItsRead_ShowsTheAppendedState()
    {
        string connection = await SeedAsync(postgres);
        await using var winner = Provider(connection);
        var observation = CommitBeforeInlineRead(winner);
        await using var provider = Provider(connection, observation);
        await using var scope = Scope(provider, Alpha);

        Assert.Equal((5, 20m), await CurrentAsync(scope));

        Assert.Null(observation.BeforeInlineRead); // The append ran.
        Assert.Single(observation.Commands);
    }

    [Fact]
    public async Task StockReceipt_WithAnAppendCommittedJustBeforeItsStateRead_ReturnsAConflict()
    {
        string connection = await SeedAsync(postgres);
        await using var winner = Provider(connection);
        await using var provider = Provider(connection, CommitBeforeInlineRead(winner));
        await using (var scope = Scope(provider, Alpha))
        {
            var database = Context(scope);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal("conflict", Status(await AppendAsync(scope, 3, InitialBatch)));
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await AssertReadAsync(winner, (5, 20m));
    }

    private static QueryObservation CommitBeforeInlineRead(ServiceProvider winner) =>
        new(Schema)
        {
            BeforeInlineRead = async cancellation =>
            {
                await using var scope = Scope(winner, Alpha);
                var database = Context(scope);
                await using var transaction = await database.Database.BeginTransactionAsync(
                    cancellation
                );
                Proposed(await AppendAsync(scope, 3, WinningBatch));
                await database.SaveChangesAsync(cancellation);
                await transaction.CommitAsync(cancellation);
            },
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentQuery_WithAMissingOrTenantlessContext_IsRejected(bool tenantless)
    {
        string connection = await SeedAsync(postgres);
        await using var provider = Provider(connection);
        await using var scope = provider.CreateAsyncScope();
        if (tenantless)
            scope
                .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                .Initialize(TenantContext.Tenantless());
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => CurrentAsync(scope));
    }

    [Fact]
    public async Task NegativeAvailable_InStoredState_IsShownByTheCurrentQuery()
    {
        string connection = await OverReservedAsync();
        await using var provider = Provider(connection);
        await using var scope = Scope(provider, Alpha);
        var current = await scope
            .ServiceProvider.GetRequiredService<IStockPositionQueries>()
            .ReadCurrentAsync(Id, Token);
        Assert.NotNull(current);
        Assert.Equal((3, 5m, 8m), (current.Version, current.OnHand, current.Reserved));
    }

    [Fact]
    public async Task StockReceipt_OnNegativeAvailable_IsAcceptedWhenItEndsAtZero()
    {
        string connection = await OverReservedAsync();
        await using var provider = Provider(connection);
        await CommitBatchAsync(provider, 3, [3m]);
        await using var scope = Scope(provider, Alpha);
        Assert.Equal((4, 8m), await CurrentAsync(scope));
    }

    [Fact]
    public async Task StockReceipt_OnNegativeAvailable_IsRejectedWhenItEndsBelowZero()
    {
        string connection = await OverReservedAsync();
        await using var provider = Provider(connection);
        await using var scope = Scope(provider, Alpha);
        var database = Context(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AppendAsync(scope, 3, [2m]));
        Assert.Empty(database.ChangeTracker.Entries());
    }

    // An earlier rule let more be reserved than was on hand: the stored state has -3 available.
    private async Task<string> OverReservedAsync()
    {
        string connection = await SeedAsync(postgres); // Version 3, on-hand 5.
        await Sql.ExecuteAsync(
            connection,
            $"UPDATE {Schema}.{CurrentTable} SET state = jsonb_set(state, '{{state,reserved}}', '8')",
            Token
        );
        return connection;
    }
}
