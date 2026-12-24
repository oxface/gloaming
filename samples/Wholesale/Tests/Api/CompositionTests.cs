using System.Net;
using System.Net.Http.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: ActorIdentity and Tenancy in one HTTP pipeline.
// Protects: Access identity mapping and Organization selection.
public sealed class CompositionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("https://identity.test", "application-alpha")]
    [InlineData("https://other-identity.test", "application-beta")]
    public async Task ExternalSubjectAndEmail_SharedByTwoIssuers_MapToASeparateUserPerIssuer(
        string issuer,
        string user
    )
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        using var request = app.Request("/identity", issuer);
        using var response = await client.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal(
            new IdentityResponse(ActorKind.Human, user),
            await response.Content.ReadFromJsonAsync<IdentityResponse>(Token)
        );
    }

    [Theory]
    [InlineData("/identity", false)]
    [InlineData("/identity", true)]
    [InlineData("/organizations/north-supply/catalog", false)]
    public async Task ExternalIdentity_UnknownOrAmbiguous_IsForbiddenAsAnActorMappingFailure(
        string path,
        bool duplicateSubject
    )
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        using var request = app.Request(
            path,
            duplicateSubject ? "https://identity.test" : "https://unknown.test",
            duplicateSubject
        );
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(Token);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(403, problem!.Status);
        Assert.Equal("Actor mapping failed.", problem.Title);
    }

    [Fact]
    public async Task Member_OfTwoOrganizations_IsAdmittedToTheOneEachRequestSelects()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        foreach (
            var (organization, tenant) in new[]
            {
                ("north-supply", "wholesale-alpha"),
                ("south-supply", "wholesale-beta"),
            }
        )
        {
            using var request = app.Request(
                $"/organizations/{organization}/identity",
                "https://identity.test"
            );
            using var response = await client.SendAsync(request, Token);
            response.EnsureSuccessStatusCode();
            Assert.Equal(
                new TenantIdentityResponse(ActorKind.Human, "application-alpha", tenant),
                await response.Content.ReadFromJsonAsync<TenantIdentityResponse>(Token)
            );
        }
    }

    [Theory]
    [InlineData("north-supply", "wholesale-alpha", 42)]
    [InlineData("south-supply", "wholesale-beta", 7)]
    public async Task AnonymousCatalogRead_ForEitherOrganization_ReturnsThatOrganizationsStock(
        string organization,
        string tenant,
        int quantity
    )
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        var result = await client.GetFromJsonAsync<CatalogResponse>(
            $"/organizations/{organization}/catalog",
            Token
        );
        Assert.Equal(
            new CatalogResponse(
                new TenantIdentityResponse(ActorKind.Anonymous, null, tenant),
                new StockAvailability("DEMO-NOTEBOOK", quantity)
            ),
            result
        );
    }

    [Fact]
    public async Task AnonymousRequest_ForUnknownOrProtectedOrganizationData_IsNotFoundOrUnauthorized()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        using var unknown = await client.GetAsync("/organizations/unknown/catalog", Token);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains(
            "Organization selection failed.",
            await unknown.Content.ReadAsStringAsync(Token)
        );
        using var protectedResponse = await client.GetAsync(
            "/organizations/north-supply/identity",
            Token
        );
        Assert.Equal(HttpStatusCode.Unauthorized, protectedResponse.StatusCode);
        using var healthy = await client.GetAsync("/health", Token);
        healthy.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task StockCatalog_OutsideHttpWithAMissingOrTenantlessContext_IsRejected()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await using var missing = app.Services.CreateAsyncScope();
        await using var tenantless = app.Services.CreateAsyncScope();
        tenantless
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.Tenantless());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            missing
                .ServiceProvider.GetRequiredService<IStockCatalog>()
                .ReadAsync("DEMO-NOTEBOOK", Token)
        );
        await Assert.ThrowsAsync<TenantRequiredException>(() =>
            tenantless
                .ServiceProvider.GetRequiredService<IStockCatalog>()
                .ReadAsync("DEMO-NOTEBOOK", Token)
        );
    }
}
