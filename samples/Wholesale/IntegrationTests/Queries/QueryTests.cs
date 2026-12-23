using Gloaming.Samples.Wholesale.IntegrationTests.Api;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Queries;

// Composes: ActorIdentity, Tenancy and Persistence RLS.
// Protects: draft-order queries.
public sealed partial class QueryTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // No live database is necessary: guards must reject input before executing SQL.
    private static readonly ApiHostLogins Unused = new(
        "Host=localhost;Database=unused",
        "Host=localhost;Database=unused",
        "Host=localhost;Database=unused"
    );
    private static Guid OtherCustomer => Guid.Parse("c1000000-0000-0000-0000-000000000200");

    private static Guid Id(int suffix) =>
        Guid.Parse($"c1000000-0000-0000-0000-{suffix:000000000000}");

    private static SearchDraftOrders Filter => new("Alpha", "EUR", 30, Limit: 1);

    [Fact]
    public async Task JoinedFiltersPrecedeCountAndDeterministicPaginationWithoutTracking()
    {
        var logins = await SeedAsync();
        var sql = new QueryProbe();
        await using var provider = SalesComposition.CreateProvider(logins, sql);
        await using var read = SalesComposition.CreateScope(provider);
        var queries = read.ServiceProvider.GetRequiredService<IDraftOrderQueries>();
        var first = await queries.SearchAsync(Filter, Token);
        Assert.Equal(3, first.TotalCount);
        Assert.Equal(Id(20), Assert.Single(first.Items).Id);
        Assert.Equal(40, first.Items[0].Total);
        Assert.Equal(2, first.Items[0].LineCount);
        Assert.Equal("Alpha Customer", first.Items[0].CustomerName);
        Assert.Equal(2, sql.Commands.Count);
        Assert.All(sql.Commands, command =>
            Assert.Contains("customer_profiles", command, StringComparison.Ordinal)
        );
        Assert.DoesNotContain(sql.Commands, command =>
            command.Contains("inventory.", StringComparison.Ordinal)
        );

        var second = await queries.SearchAsync(Filter with { Offset = 1 }, Token);
        var third = await queries.SearchAsync(Filter with { Offset = 2 }, Token);
        var beyond = await queries.SearchAsync(Filter with { Offset = 3 }, Token);
        Assert.Equal(Id(30), Assert.Single(second.Items).Id);
        Assert.Equal(Id(40), Assert.Single(third.Items).Id);
        Assert.Equal(3, second.TotalCount);
        Assert.Equal(3, third.TotalCount);
        Assert.Equal(3, beyond.TotalCount);
        Assert.Empty(beyond.Items);
        Assert.Equal(first.Items, (await queries.SearchAsync(Filter, Token)).Items);

        var all = await queries.SearchAsync(new(), Token);
        Assert.Equal(6, all.TotalCount);
        Assert.Equal(
            new[] { Id(10), Id(20), Id(30), Id(60), Id(40), Id(50) },
            all.Items.Select(item => item.Id)
        );
        var missing = await queries.SearchAsync(new(CustomerNameContains: "Absent"), Token);
        Assert.Equal(0, missing.TotalCount);
        Assert.Empty(missing.Items);
        Assert.Empty(
            read.ServiceProvider.GetRequiredService<SalesDbContext>().ChangeTracker.Entries()
        );
    }

    [Fact]
    public async Task NameFilterUsesCurrentJoinedCustomerAndLiteralCaseSensitiveSubstring()
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using (var change = SalesComposition.CreateScope(provider))
        {
            Assert.IsType<ProfileChangeResult.Updated>(
                await change
                    .ServiceProvider.GetRequiredService<ICustomerProfiles>()
                    .ChangeAsync(
                        new(
                            SalesDemoSeed.AlphaCustomerId,
                            SalesDemoSeed.AlphaAddressId,
                            1,
                            "Current %_ Customer",
                            "Alpha Street"
                        ),
                        Token
                    )
            );
        }

        await using var read = SalesComposition.CreateScope(provider);
        var queries = read.ServiceProvider.GetRequiredService<IDraftOrderQueries>();
        Assert.Empty((await queries.SearchAsync(Filter, Token)).Items);
        var page = await queries.SearchAsync(
            Filter with
            {
                CustomerNameContains = "%_",
                Limit = 100,
            },
            Token
        );
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(new[] { Id(20), Id(30), Id(40) }, page.Items.Select(item => item.Id));
        Assert.All(page.Items, row => Assert.Equal("Current %_ Customer", row.CustomerName));
        Assert.Equal(1, page.Items[0].Version);
        Assert.Equal(40, page.Items[0].Total);
        Assert.Empty(
            (await queries.SearchAsync(new(CustomerNameContains: "current"), Token)).Items
        );
        Assert.Empty((await queries.SearchAsync(new(Currency: "eur"), Token)).Items);
    }

    // On the owner's connection, which no policy holds, so only the query's own scope keeps the
    // Organizations apart. Under row security, a query that lost its scope would pass every other
    // case here.
    [Fact]
    public async Task SameDraftIdentityAndCodeInAnotherTenantRemainIsolated()
    {
        var logins = await SeedAsync();
        await using var provider = SalesComposition.CreateProvider(
            logins with
            {
                Sales = logins.Owner,
            }
        );
        await using var beta = SalesComposition.CreateScope(provider, "wholesale-beta");
        var queries = beta.ServiceProvider.GetRequiredService<IDraftOrderQueries>();
        var page = await queries.SearchAsync(new(MinimumTotal: 30), Token);
        var row = Assert.Single(page.Items);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(Id(20), row.Id);
        Assert.Equal(90, row.Total);
        Assert.Equal("Beta Customer", row.CustomerName);
        Assert.Equal(SalesDemoSeed.BetaCustomerId, row.CustomerId);
        Assert.Empty((await queries.SearchAsync(Filter, Token)).Items);
    }

    private async Task<ApiHostLogins> SeedAsync()
    {
        var logins = await SalesComposition.SetupAsync(postgres, Token);
        await using (var alpha = SalesComposition.OwnerContext(logins.Owner))
        {
            alpha.Add(
                new CustomerRow
                {
                    Id = OtherCustomer,
                    OrganizationKey = "wholesale-alpha",
                    Code = "OTHER",
                    DisplayName = "Other Customer",
                    Version = 1,
                }
            );
            foreach (
                var (suffix, total, currency) in new[]
                {
                    (10, 5m, "EUR"),
                    (20, 40m, "EUR"),
                    (30, 40m, "EUR"),
                    (40, 60m, "EUR"),
                    (50, 80m, "USD"),
                    (60, 50m, "EUR"),
                }
            )
            {
                var request = SalesStaging.Draft(Id(suffix), total, currency);
                if (suffix == 20)
                    request = request with
                    {
                        Lines =
                        [
                            new(Id(1), "DEMO-NOTEBOOK", 2, 10),
                            new(Id(2), "DEMO-NOTEBOOK", 1, 20),
                        ],
                    };

                if (suffix == 60)
                    request = request with { CustomerId = OtherCustomer };

                alpha.StageDraft(request);
            }

            await alpha.SaveChangesAsync(Token);
        }

        await using var beta = SalesComposition.OwnerContext(logins.Owner, "wholesale-beta");
        beta.StageDraft(
            SalesStaging.Draft(Id(20), 90) with
            {
                CustomerId = SalesDemoSeed.BetaCustomerId,
            }
        );
        await beta.SaveChangesAsync(Token);
        return logins;
    }
}
