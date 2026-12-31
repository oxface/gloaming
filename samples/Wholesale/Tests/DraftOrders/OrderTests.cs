using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.DraftOrders;

// Composes: ActorIdentity, Tenancy with RLS and the EntityFrameworkCore save coordinator.
// Protects: draft-order graph persistence.
public sealed partial class OrderTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Guid Id { get; } = Guid.Parse("d1100000-0000-0000-0000-000000000001");
    private static Guid First { get; } = Guid.Parse("d1100000-0000-0000-0000-000000000011");
    private static Guid Second { get; } = Guid.Parse("d1100000-0000-0000-0000-000000000012");

    [Fact]
    public async Task NewDraft_InTheCallerTransaction_IsVisibleToOthersOnlyAfterCommit()
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var write = SalesComposition.CreateScope(provider);
        var database = write.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var result = Assert.IsType<DraftOrderChangeResult.Changed>(await CreateNewAsync(write));
        Guid id = result.Proposed.Id;
        Assert.Equal(1, result.Proposed.Version);
        Assert.Equal(40, result.Proposed.Total);
        await using (var observer = SalesComposition.CreateScope(provider))
            Assert.Null(
                await observer
                    .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                    .ReadAsync(id, Token)
            );

        await database.SaveChangesAsync(Token);
        await using (var observer = SalesComposition.CreateScope(provider))
            Assert.Null(
                await observer
                    .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                    .ReadAsync(id, Token)
            );

        await transaction.CommitAsync(Token);
        await using var committed = SalesComposition.CreateScope(provider);
        Assert.Equivalent(
            result.Proposed,
            await committed
                .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                .ReadAsync(id, Token)
        );
    }

    [Theory]
    [InlineData("limit")]
    [InlineData("invalid-later-child")]
    [InlineData("unknown-sku")]
    [InlineData("empty")]
    public async Task LineBatch_RejectedByStaging_LeavesTheDraftUnchangedThroughCommit(string fault)
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var scope = SalesComposition.CreateScope(provider);
        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        DraftOrderLineChange[] changes = fault switch
        {
            "limit" =>
            [
                new DraftOrderLineChange.Change(First, 3, 10),
                new DraftOrderLineChange.Change(Second, 4, 20),
            ],
            "invalid-later-child" =>
            [
                new DraftOrderLineChange.Change(First, 3, 10),
                new DraftOrderLineChange.Change(Second, 0, 20),
            ],
            "unknown-sku" =>
            [
                new DraftOrderLineChange.Change(First, 3, 10),
                new DraftOrderLineChange.Add(new(Guid.NewGuid(), "UNKNOWN", 1, 5)),
            ],
            "empty" =>
            [
                new DraftOrderLineChange.Remove(First),
                new DraftOrderLineChange.Remove(Second),
            ],
            _ => throw new InvalidOperationException(),
        };
        if (fault is "invalid-later-child" or "empty")
            Assert.IsType<DraftOrderChangeResult.Invalid>(await ChangeAsync(scope, 1, changes));
        else if (fault == "limit")
            Assert.IsType<DraftOrderChangeResult.LimitExceeded>(
                await ChangeAsync(scope, 1, changes)
            );
        else
            Assert.Equal(
                new DraftOrderChangeResult.UnknownSku("UNKNOWN"),
                await ChangeAsync(scope, 1, changes)
            );

        Assert.False(database.ChangeTracker.HasChanges());
        var loaded = Assert.Single(database.ChangeTracker.Entries<DraftOrderRow>()).Entity;
        Assert.Equal(1, loaded.Version);
        Assert.Equal(2, loaded.Lines.Single(line => line.Id == First).Quantity);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await AssertOriginalAsync(provider);
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("sku")]
    public async Task DraftCreation_WithAnUnknownCustomerOrSku_StagesNothing(string missing)
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var scope = SalesComposition.CreateScope(provider);
        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var request = NewRequest() with
        {
            CustomerId =
                missing == "customer"
                    ? SalesDemoSeed.BetaCustomerId
                    : SalesDemoSeed.AlphaCustomerId,
            Lines = missing == "sku" ? [new(First, "UNKNOWN", 1, 10)] : NewRequest().Lines,
        };
        var result = await scope
            .ServiceProvider.GetRequiredService<DraftOrderStaging>()
            .CreateNewAsync(request, Token);
        if (missing == "customer")
            Assert.IsType<DraftOrderChangeResult.CustomerNotFound>(result);
        else
            Assert.Equal(new DraftOrderChangeResult.UnknownSku("UNKNOWN"), result);

        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Fact]
    public async Task LineRemoval_FromOneDraft_KeepsTheSameLineIdInAnotherDraft()
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        Guid other = Guid.NewGuid();
        await using var owner = SalesComposition.OwnerContext(logins.Owner);
        owner.Sales.StageDraft(Request(other));
        await owner.Sales.SaveChangesAsync(Token);

        await using (var remove = SalesComposition.CreateScope(provider))
        {
            var database = remove.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<DraftOrderChangeResult.Changed>(
                await ChangeAsync(remove, 1, [new DraftOrderLineChange.Remove(Second)])
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertOrderAsync(provider, 2, 20, new DraftOrderLine(First, "DEMO-NOTEBOOK", 2, 10));
        await using var read = SalesComposition.CreateScope(provider);
        var otherOrder = await read
            .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
            .ReadAsync(other, Token);
        Assert.NotNull(otherOrder);
        Assert.Equal(1, otherOrder.Version);
        Assert.Equal(40, otherOrder.Total);
        Assert.Equal(2, otherOrder.Lines.Count);
        Assert.Contains(otherOrder.Lines, line => line.Id == Second);
        Assert.Equal(3, await owner.Sales.DraftOrderLines.CountAsync(Token));
    }

    // Each case lacks one of the two, so only the check of that one can refuse.
    [Theory]
    [InlineData("transaction")]
    [InlineData("human actor")]
    public async Task DraftCreation_WithoutATransactionOrAHumanActor_IsRejectedWithoutTracking(
        string missing
    )
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var scope =
            missing == "human actor"
                ? provider.CreateAsyncScope()
                : SalesComposition.CreateScope(provider);
        if (missing == "human actor")
        {
            scope
                .ServiceProvider.GetRequiredService<Gloaming.Tenancy.ITenantContextInitializer>()
                .Initialize(
                    Gloaming.Tenancy.TenantContext.ForTenant(
                        new Gloaming.Tenancy.TenantId("wholesale-alpha")
                    )
                );
            scope
                .ServiceProvider.GetRequiredService<Gloaming.ActorIdentity.IActorContextInitializer>()
                .Initialize(new(Gloaming.ActorIdentity.Actor.System(new("system"))));
        }

        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction =
            missing == "transaction" ? null : await database.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateNewAsync(scope));
        Assert.Empty(database.ChangeTracker.Entries());
    }

    private static CreateDraftOrder Request(Guid? id = null) =>
        new(
            id ?? Id,
            SalesDemoSeed.AlphaCustomerId,
            (id ?? Id).ToString("N"),
            "EUR",
            100,
            [new(First, "DEMO-NOTEBOOK", 2, 10), new(Second, "DEMO-NOTEBOOK", 1, 20)]
        );

    private static CreateNewDraftOrder NewRequest() =>
        new(Guid.NewGuid(), SalesDemoSeed.AlphaCustomerId, "EUR", 100, Request().Lines);

    private static Task<DraftOrderChangeResult> CreateNewAsync(AsyncServiceScope scope) =>
        scope
            .ServiceProvider.GetRequiredService<DraftOrderStaging>()
            .CreateNewAsync(NewRequest(), Token);

    private static Task<DraftOrderChangeResult> ChangeAsync(
        AsyncServiceScope scope,
        long version,
        IReadOnlyList<DraftOrderLineChange> changes
    ) =>
        scope
            .ServiceProvider.GetRequiredService<DraftOrderStaging>()
            .ChangeLinesAsync(new(Id, version, changes), Token);

    private Task<ApiHostLogins> SetupAsync() => SalesComposition.SetupAsync(postgres, Token);

    private async Task<ApiHostLogins> SeedAsync()
    {
        var logins = await SetupAsync();
        await using var owner = SalesComposition.OwnerContext(logins.Owner);
        owner.Sales.StageDraft(Request());
        await owner.Sales.SaveChangesAsync(Token);
        return logins;
    }

    private static Task AssertOriginalAsync(ServiceProvider provider) =>
        AssertOrderAsync(
            provider,
            1,
            40,
            new(First, "DEMO-NOTEBOOK", 2, 10),
            new(Second, "DEMO-NOTEBOOK", 1, 20)
        );

    private static async Task AssertOrderAsync(
        ServiceProvider provider,
        long version,
        decimal total,
        params DraftOrderLine[] lines
    )
    {
        await using var read = SalesComposition.CreateScope(provider);
        var order = await read
            .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
            .ReadAsync(Id, Token);
        Assert.NotNull(order);
        Assert.Equal(version, order.Version);
        Assert.Equal(total, order.Total);
        Assert.Equal(100, order.TotalLimit);
        Assert.Equal("EUR", order.Currency);
        Assert.Equal(SalesDemoSeed.AlphaCustomerId, order.CustomerId);
        Assert.Equal(lines.OrderBy(line => line.Id), order.Lines.OrderBy(line => line.Id));
    }
}
