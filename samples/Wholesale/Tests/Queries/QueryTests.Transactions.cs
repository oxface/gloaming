using System.Data;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.Queries;

// Composes: Tenancy and Persistence RLS.
// Protects: caller-owned query snapshots.
public sealed partial class QueryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountAndPage_InTheCallersTransaction_ShareASnapshotOnlyUnderRepeatableRead(
        bool repeatable
    )
    {
        var logins = await SeedAsync();
        var probe = new QueryProbe(async () =>
        {
            await using var writer = SalesComposition.OwnerContext(logins.Owner);
            writer.StageDraft(SalesStaging.Draft(Id(70), 50));
            await writer.SaveChangesAsync(Token);
        });
        await using var reader = SalesComposition.CreateProvider(logins, probe);
        await using (var scope = SalesComposition.CreateScope(reader))
        {
            var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(
                repeatable ? IsolationLevel.RepeatableRead : IsolationLevel.ReadCommitted,
                Token
            );
            var page = await scope
                .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                .SearchAsync(Filter with { Limit = 100 }, Token);
            Assert.Equal(3, page.TotalCount);
            Assert.Equal(
                repeatable
                    ? new[] { Id(20), Id(30), Id(40) }
                    : new[] { Id(20), Id(30), Id(70), Id(40) },
                page.Items.Select(item => item.Id)
            );
            await transaction.CommitAsync(Token);
        }

        await using var fresh = SalesComposition.CreateScope(reader);
        var current = await fresh
            .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
            .SearchAsync(Filter with { Limit = 100 }, Token);
        Assert.Equal(4, current.TotalCount);
        Assert.Equal(4, current.Items.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DraftSearch_OfAStagedLineChange_ShowsTheNewTotalOnlyAfterCommit(bool commit)
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using (var write = SalesComposition.CreateScope(provider))
        {
            var database = write.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var commands = write.ServiceProvider.GetRequiredService<DraftOrderStaging>();
            Assert.IsType<DraftOrderChangeResult.Changed>(
                await commands.ChangeLinesAsync(
                    new(Id(20), 1, [new DraftOrderLineChange.Change(Id(1), 4, 10)]),
                    Token
                )
            );
            var local = await write
                .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                .SearchAsync(Filter with { Limit = 100 }, Token);
            Assert.Equal(40, local.Items.Single(row => row.Id == Id(20)).Total);
            await database.SaveChangesAsync(Token);
            await using (var observer = SalesComposition.CreateScope(provider))
            {
                var outside = await observer
                    .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                    .SearchAsync(Filter with { Limit = 100 }, Token);
                Assert.Equal(40, outside.Items.Single(row => row.Id == Id(20)).Total);
            }

            if (commit)
                await transaction.CommitAsync(Token);
            else
                await transaction.RollbackAsync(Token);
        }

        await using var read = SalesComposition.CreateScope(provider);
        var result = await read
            .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
            .SearchAsync(Filter with { Limit = 100 }, Token);
        var order = result.Items.Single(row => row.Id == Id(20));
        Assert.Equal(commit ? 60 : 40, order.Total);
        Assert.Equal(commit ? 2 : 1, order.Version);
        Assert.Equal(3, result.TotalCount);
    }

    [Fact]
    public async Task DraftSearch_AfterRejectedAndStaleChanges_ShowsTheDraftUnchanged()
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using (var rejected = SalesComposition.CreateScope(provider))
        {
            var database = rejected.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var commands = rejected.ServiceProvider.GetRequiredService<DraftOrderStaging>();
            Assert.Equal(
                new DraftOrderChangeResult.LimitExceeded(100, 110),
                await commands.ChangeLinesAsync(
                    new(Id(20), 1, [new DraftOrderLineChange.Change(Id(1), 9, 10)]),
                    Token
                )
            );
            Assert.IsType<DraftOrderChangeResult.Conflict>(
                await commands.ChangeLinesAsync(
                    new(Id(20), 2, [new DraftOrderLineChange.Change(Id(1), 3, 10)]),
                    Token
                )
            );
            Assert.False(database.ChangeTracker.HasChanges());
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = SalesComposition.CreateScope(provider);
        var page = await read
            .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
            .SearchAsync(new(), Token);
        var row = Assert.Single(page.Items, item => item.Id == Id(20));
        Assert.Equal(1, row.Version);
        Assert.Equal(40, row.Total);
        Assert.Equal(2, row.LineCount);
    }

    [Fact]
    public async Task DraftSearch_WithAMissingOrTenantlessContext_IsRejected()
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var missing = provider.CreateAsyncScope();
        await using var tenantless = provider.CreateAsyncScope();
        tenantless
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.Tenantless());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            missing
                .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                .SearchAsync(new(), Token)
        );
        await Assert.ThrowsAsync<TenantRequiredException>(() =>
            tenantless
                .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                .SearchAsync(new(), Token)
        );
    }

    [Theory]
    [InlineData("null")]
    [InlineData("name")]
    [InlineData("currency")]
    [InlineData("minimum")]
    [InlineData("offset")]
    [InlineData("limit-zero")]
    [InlineData("limit-large")]
    public async Task DraftSearch_WithInvalidInput_IsRejectedBeforeAnyCommand(string invalid)
    {
        var probe = new QueryProbe();
        await using var provider = SalesComposition.CreateProvider(Unused, probe);
        await using var scope = SalesComposition.CreateScope(provider);
        SearchDraftOrders request = invalid switch
        {
            "null" => null!,
            "name" => new(CustomerNameContains: " "),
            "currency" => new(Currency: " "),
            "minimum" => new(MinimumTotal: -1),
            "offset" => new(Offset: -1),
            "limit-zero" => new(Limit: 0),
            "limit-large" => new(Limit: 101),
            _ => throw new InvalidOperationException(),
        };
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            scope
                .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                .SearchAsync(request, Token)
        );
        Assert.Empty(probe.Commands);
    }
}
