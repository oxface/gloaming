using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Samples.Wholesale.Tests.Scenarios.EventPersistence;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.EventPersistence;

// Composes: EventSourcing inline state, Events history and Tenancy.
// Protects: Inventory receipt and on-hand rules.
public sealed partial class AppendTests
{
    [Fact]
    public async Task StockReceipt_ByARoleThatCannotReadEvents_CommitsWhileHistoryReadIsDenied()
    {
        string connection = await SeedAsync();
        string schema = Schema;
        string role = "inline_writer_" + Guid.NewGuid().ToString("N");
        await Sql.ExecuteAsync(
            connection,
            $"""
            CREATE ROLE {role} LOGIN PASSWORD 'test-only-inline';
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA {schema} TO {role};
            REVOKE SELECT ON {schema}.events FROM {role};
            """,
            Token
        );
        var restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "test-only-inline",
        };
        await using var provider = Provider(restricted.ConnectionString);
        await using (var read = Scope(provider, Alpha))
        {
            Assert.Equal((3, 5m), await CurrentAsync(read));
            var failure = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await read
                    .ServiceProvider.GetRequiredService<StockPositionHistoryReader>()
                    .ReadCurrentAsync(Id, Token);
            });
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
        }

        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal((5, 20m), Proposed(await AppendAsync(write, 3, WinningBatch)));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var administrator = Provider(connection);
        await AssertReadAsync(administrator, (5, 20m));
    }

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
        string connection = await SeedAsync();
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

    [Fact]
    public async Task CurrentQuery_WithAnAppendCommittedJustBeforeItsRead_ShowsTheAppendedState()
    {
        string connection = await SeedAsync();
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
        string connection = await SeedAsync();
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

    [Fact]
    public async Task ReceiptBatch_WithAnInvalidSecondQuantity_IsRejectedWithoutTracking()
    {
        string connection = await SeedAsync();
        await using var provider = Provider(connection);
        await using (var scope = Scope(provider, Alpha))
        {
            var database = Context(scope);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                AppendAsync(scope, 3, [7m, -1m])
            );
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await AssertReadAsync(provider, (3, 5m));
        await CommitBatchAsync(provider, 3, WinningBatch);
        await AssertReadAsync(provider, (5, 20m));
    }

    [Fact]
    public async Task ReceiptBatch_OverflowingTheOnHandQuantity_IsRejectedWithoutTracking()
    {
        string connection = await SeedAsync();
        await using var provider = Provider(connection);
        await using (var scope = Scope(provider, Alpha))
        {
            var database = Context(scope);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<OverflowException>(() =>
                AppendAsync(scope, 3, [7m, decimal.MaxValue])
            );
            Assert.Empty(database.ChangeTracker.Entries());
        }

        await AssertReadAsync(provider, (3, 5m));
        await CommitBatchAsync(provider, 3, WinningBatch);
        await AssertReadAsync(provider, (5, 20m));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentQuery_WithAMissingOrTenantlessContext_IsRejected(bool tenantless)
    {
        string connection = await SeedAsync();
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

    [Theory]
    [InlineData("null")]
    [InlineData("stock-item")]
    [InlineData("stocking-location")]
    [InlineData("base-unit")]
    public async Task StateRow_HoldingNoValidStockPosition_IsRejectedAsCorrupt(string damage)
    {
        string connection = await SeedAsync();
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
        string connection = await SeedAsync();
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
        string connection = await SeedAsync();
        await Sql.ExecuteAsync(
            connection,
            $"UPDATE {Schema}.{CurrentTable} SET state = {body}",
            Token
        );
        await using var provider = Provider(connection);
        await using var scope = Scope(provider, Alpha);
        await Assert.ThrowsAsync<InvalidDataException>(() => CurrentAsync(scope));
    }

    private const string CurrentTable = "stock_position_current";

    // An earlier rule let more be reserved than was on hand: the stored state has -3 available.
    private async Task<string> OverReservedAsync()
    {
        string connection = await SeedAsync(); // Version 3, on-hand 5.
        await Sql.ExecuteAsync(
            connection,
            $"UPDATE {Schema}.{CurrentTable} SET state = jsonb_set(state, '{{state,reserved}}', '8')",
            Token
        );
        return connection;
    }

    private static async Task<(long Version, decimal Amount)?> CurrentAsync(
        AsyncServiceScope scope,
        Guid? id = null
    )
    {
        var current = await scope
            .ServiceProvider.GetRequiredService<IStockPositionQueries>()
            .ReadCurrentAsync(id ?? Id, Token);
        return current is null ? null : (current.Version, current.OnHand);
    }

    private static async Task CommitBatchAsync(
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
}
