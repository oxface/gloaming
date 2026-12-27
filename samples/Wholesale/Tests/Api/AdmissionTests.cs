using System.Net;
using System.Net.Http.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: ActorIdentity and Tenancy in the HTTP pipeline.
// Protects: Access membership admission.
public sealed class AdmissionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LinkedIdentity_FromASecondIssuer_MapsToTheSameApplicationUser()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        using var request = app.Request("/identity", "https://linked-identity.test");
        using var response = await client.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal(
            new IdentityResponse(ActorKind.Human, "application-alpha"),
            await response.Content.ReadFromJsonAsync<IdentityResponse>(Token)
        );
    }

    [Theory]
    [InlineData("https://IDENTITY.test")]
    [InlineData("https://identity.test/")]
    public async Task ExternalIssuer_DifferingOnlyInCaseOrTrailingSlash_IsForbidden(string issuer)
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        using var request = app.Request("/identity", issuer);
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task NonMember_SignedIn_ReadsThePublicCatalogButNotTheIdentityStockOrDraftOrders()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        using var publicRequest = app.Request(
            "/organizations/north-supply/catalog",
            "https://other-identity.test"
        );
        using var response = await client.SendAsync(publicRequest, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal(
            new CatalogResponse(
                new TenantIdentityResponse(ActorKind.Human, "application-beta", "wholesale-alpha"),
                new StockAvailability("DEMO-NOTEBOOK", 42)
            ),
            await response.Content.ReadFromJsonAsync<CatalogResponse>(Token)
        );

        foreach (
            string path in new[]
            {
                "/organizations/north-supply/identity",
                "/organizations/north-supply/stock/DEMO-NOTEBOOK",
                "/organizations/north-supply/draft-orders",
            }
        )
        {
            using var denied = app.Request(path, "https://other-identity.test");
            using var denial = await client.SendAsync(denied, Token);
            Assert.Equal((path, HttpStatusCode.NotFound), (path, denial.StatusCode));
        }

        // Sales also answers 404 to a caller without a grant on the draft. These requests carry no
        // antiforgery token, so one that is admitted gets 400 before Sales looks for the draft.
        using var secure = app.SecureClient();
        foreach (
            var (method, path, body) in new (HttpMethod, string, object)[]
            {
                (HttpMethod.Post, DraftOrderTests.DraftPath() + "/submit", new SubmitDraft(1)),
                (
                    HttpMethod.Put,
                    DraftOrderTests.DraftPath() + "/lines",
                    new DraftLinesEdit(1, [], [], [DraftOrderAccessDemoSeed.LineId])
                ),
            }
        )
        {
            using var denied = app.Request(path, "https://other-identity.test");
            denied.Method = method;
            denied.Content = JsonContent.Create(body, body.GetType());
            using var denial = await secure.SendAsync(denied, Token);
            Assert.Equal((path, HttpStatusCode.NotFound), (path, denial.StatusCode));
        }

        using var allowed = app.Request(
            "/organizations/south-supply/identity",
            "https://other-identity.test"
        );
        using var admission = await client.SendAsync(allowed, Token);
        admission.EnsureSuccessStatusCode();
        Assert.Equal(
            new TenantIdentityResponse(ActorKind.Human, "application-beta", "wholesale-beta"),
            await admission.Content.ReadFromJsonAsync<TenantIdentityResponse>(Token)
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Membership_AbsentOrSuspended_AnswersAsAnUnknownOrganizationAndSetsNoTenant(
        int status
    )
    {
        bool published = true;
        await using var app = await ApiHost.StartAsync(postgres, configureHost: builder =>
            ObservePublication(builder, value => published = value)
        );
        await app.ExecuteAsync(
            status == 0
                ? "DELETE FROM access.memberships WHERE user_id = 'application-alpha' AND organization_id = 'wholesale-alpha'"
                : "UPDATE access.memberships SET status = @status WHERE user_id = 'application-alpha' AND organization_id = 'wholesale-alpha'",
            status == 0 ? [] : [new Npgsql.NpgsqlParameter("status", status)]
        );
        using var client = app.GetTestClient();
        using var request = app.Request(
            "/organizations/north-supply/identity",
            "https://identity.test"
        );
        using var response = await client.SendAsync(request, Token);
        Assert.False(published);
        var denial = await response.Content.ReadFromJsonAsync<ProblemDetails>(Token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var unknown = app.Request("/organizations/unknown/identity", "https://identity.test");
        using var unknownResponse = await client.SendAsync(unknown, Token);
        var missing = await unknownResponse.Content.ReadFromJsonAsync<ProblemDetails>(Token);
        Assert.Equal(denial!.Status, missing!.Status);
        Assert.Equal(denial.Title, missing.Title);
    }

    [Fact]
    public async Task OrganizationRoute_WithOnlyAllowAnonymous_IsNotFoundForAnonymousCallers()
    {
        await using var app = await ApiHost.StartAsync(postgres, configureApp: app =>
            app.MapGet("/organizations/{organization}/member-without-auth", () => Results.Ok())
                .AllowAnonymous()
        );
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(
            "/organizations/north-supply/member-without-auth",
            Token
        );
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task MembershipReadFailure_OnAProtectedRoute_IsAServerErrorRatherThanADenial()
    {
        bool published = true;
        int downstream = 0;
        await using var app = await ApiHost.StartAsync(
            postgres,
            configureHost: builder => ObservePublication(builder, value => published = value),
            // The builder is the Api's WebApplication, so this middleware runs after the Api's own.
            configureApp: app =>
                ((IApplicationBuilder)app).Use(
                    async (context, next) =>
                    {
                        downstream++;
                        await next(context);
                    }
                )
        );
        await app.ExecuteAsync("ALTER TABLE access.memberships RENAME TO memberships_unavailable");
        using var client = app.GetTestClient();
        using var request = app.Request(
            "/organizations/north-supply/identity",
            "https://identity.test"
        );
        using var failed = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.False(published);
        Assert.Equal(0, downstream);
        await app.ExecuteAsync("ALTER TABLE access.memberships_unavailable RENAME TO memberships");
        using var retry = app.Request(
            "/organizations/north-supply/identity",
            "https://identity.test"
        );
        using var recovered = await client.SendAsync(retry, Token);
        recovered.EnsureSuccessStatusCode();
        Assert.True(published);
        Assert.Equal(1, downstream);
    }

    [Theory]
    [InlineData("NORTH-SUPPLY", 200)]
    [InlineData("north_supply", 404)]
    [InlineData("north%20supply", 404)]
    public async Task OrganizationSlug_InAnotherSpelling_MatchesOnlyWhenJustTheCaseDiffers(
        string candidate,
        int status
    )
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/organizations/{candidate}/catalog", Token);
        Assert.Equal(status, (int)response.StatusCode);
        if (status == 200)
            Assert.Equal(
                "wholesale-alpha",
                (await response.Content.ReadFromJsonAsync<CatalogResponse>(Token))!.Context.TenantId
            );
    }

    private static void ObservePublication(IWebHostBuilder builder, Action<bool> observe) =>
        builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter>(new PublicationObserver(observe))
        );

    // Runs before the host's own middleware, so it sees the tenant after the request has left them.
    private sealed class PublicationObserver(Action<bool> observe) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(
                    async (context, following) =>
                    {
                        var tenant =
                            context.RequestServices.GetRequiredService<ITenantContextAccessor>();
                        try
                        {
                            await following(context);
                        }
                        finally
                        {
                            try
                            {
                                _ = tenant.Current;
                                observe(true);
                            }
                            catch (InvalidOperationException)
                            {
                                observe(false);
                            }
                        }
                    }
                );
                next(app);
            };
    }
}
