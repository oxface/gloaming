using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Api.HttpIntegration;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Gloaming.Tenancy.AspNetCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Composes: ActorIdentity and Tenancy in one HTTP pipeline.
// Protects: Access identity mapping and Organization selection.
[Collection("Native telemetry")]
public sealed partial class CompositionTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    [Theory]
    [InlineData("https://identity.test", "application-alpha")]
    [InlineData("https://other-identity.test", "application-beta")]
    public async Task ValidatedExternalPairMapsToApplicationUserWithoutUsingEmail(
        string issuer,
        string user
    )
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var request = Request(app, "/identity", issuer);
        using var response = await client.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal(
            new IdentityResponse(ActorKind.Human, user),
            await response.Content.ReadFromJsonAsync<IdentityResponse>(Token)
        );
        using var publicRequest = Request(app, "/public-identity", issuer);
        using var publicResponse = await client.SendAsync(publicRequest, Token);
        Assert.Equal(
            new IdentityResponse(ActorKind.Human, user),
            await publicResponse.Content.ReadFromJsonAsync<IdentityResponse>(Token)
        );
    }

    [Fact]
    public async Task AnonymousPublicIdentityIsExplicitAndProtectedIdentityKeepsNativeChallenge()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var anonymous = await client.GetAsync("/public-identity", Token);
        Assert.Equal(
            new IdentityResponse(ActorKind.Anonymous, null),
            await anonymous.Content.ReadFromJsonAsync<IdentityResponse>(Token)
        );
        using var protectedResponse = await client.GetAsync("/identity", Token);
        Assert.Equal(HttpStatusCode.Unauthorized, protectedResponse.StatusCode);
    }

    [Theory]
    [InlineData("/identity", false)]
    [InlineData("/public-identity", false)]
    [InlineData("/public-identity", true)]
    [InlineData("/organizations/north-supply/catalog", false)]
    public async Task UnknownOrAmbiguousExternalIdentityUsesConsumerMappingRejection(
        string path,
        bool duplicateSubject
    )
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var request = Request(
            app,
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
    public async Task SameActorSelectsDifferentOrganizationsInSeparateRequests()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        foreach (
            var (organization, tenant) in new[]
            {
                ("north-supply", "wholesale-alpha"),
                ("south-supply", "wholesale-beta"),
            }
        )
        {
            using var request = Request(
                app,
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
    public async Task AnonymousCatalogReadsUseSelectedTenantAndInventoryContract(
        string organization,
        string tenant,
        int quantity
    )
    {
        await using var app = await StartAsync();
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

    [Theory]
    [InlineData("NORTH-SUPPLY.WHOLESALE.EXAMPLE.TEST.:8443", "wholesale-alpha", 42)]
    [InlineData("south-supply.wholesale.example.test", "wholesale-beta", 7)]
    public async Task ConfiguredSubdomainAlternativeUsesSameCanonicalRegistry(
        string host,
        string tenant,
        int quantity
    )
    {
        await using var app = await StartAsync(subdomain: true);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/catalog");
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal(
            new CatalogResponse(
                new TenantIdentityResponse(ActorKind.Anonymous, null, tenant),
                new StockAvailability("DEMO-NOTEBOOK", quantity)
            ),
            await response.Content.ReadFromJsonAsync<CatalogResponse>(Token)
        );
    }

    // Native host filtering through UseTenantSubdomainHosts is proven in TenancyAspNetCore.Tests.
    [Theory]
    [InlineData("wholesale.example.test", 400)]
    [InlineData("unknown.wholesale.example.test", 404)]
    [InlineData("nested.north-supply.wholesale.example.test", 404)]
    public async Task SubdomainSelectionRejectsUnsafeCatalogRequests(string host, int status)
    {
        await using var app = await StartAsync(subdomain: true);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/catalog");
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(status, (int)response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(Token);
        Assert.Equal(status, problem!.Status);
        Assert.Equal(
            status == 400 ? "Select an Organization." : "Organization selection failed.",
            problem.Title
        );
    }

    [Fact]
    public async Task UnknownOrganizationGetsConsumerFailureWhileProtectedReadKeepsNativeChallenge()
    {
        await using var app = await StartAsync();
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InventoryContractRequiresTenantForCallsOutsideHttp(bool tenantless)
    {
        await using var app = await StartAsync();
        using var scope = app.Services.CreateScope();
        if (tenantless)
            scope
                .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                .Initialize(TenantContext.Tenantless());
        var catalog = scope.ServiceProvider.GetRequiredService<IStockCatalog>();
        if (tenantless)
            await Assert.ThrowsAsync<TenantRequiredException>(() =>
                catalog.ReadAsync("DEMO-NOTEBOOK", Token)
            );
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                catalog.ReadAsync("DEMO-NOTEBOOK", Token)
            );
    }

    // The table owner sets up and inspects each disposable database; the host itself runs only on
    // the two restricted logins that ApiLogins creates, as the product setup does.
    private sealed record TestLogins(string Owner, string Access, string Sales);

    private static readonly ConditionalWeakTable<WebApplication, TestLogins> Hosts = new();

    private async Task<TestLogins> NewLoginsAsync(string? owner = null, bool pooledSales = false)
    {
        owner ??= await postgres.CreateDatabaseAsync(Token);
        // Each host owns a disposable database; retaining a pool per database exhausts the shared test server.
        var settings = new NpgsqlConnectionStringBuilder(owner) { Pooling = false };
        string suffix = Guid.NewGuid().ToString("N");
        string password = Guid.NewGuid().ToString("N");
        return new(
            settings.ConnectionString,
            new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            {
                Username = "http_access_" + suffix,
                Password = password,
            }.ConnectionString,
            new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            {
                Username = "http_sales_" + suffix,
                Password = password,
                Pooling = pooledSales,
                MaxPoolSize = 1,
            }.ConnectionString
        );
    }

    private async Task<WebApplication> StartAsync(
        bool subdomain = false,
        Action<WebApplication>? beforeContext = null,
        Action<WebApplication>? afterContext = null,
        TestLogins? logins = null,
        bool initialize = true,
        bool provision = true,
        Action<WebApplicationBuilder>? configureHost = null
    )
    {
        logins ??= await NewLoginsAsync();
        if (initialize)
        {
            await DemoSetup.MigrateAsync(logins.Owner, Token);
            await SeedAsync(logins.Owner);
        }

        if (provision)
            await ApiLogins.CreateAsync(logins.Owner, logins.Access, logins.Sales, Token);

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = "Testing" }
        );
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Oidc:Authority"] = "https://identity.test",
                ["Oidc:ClientId"] = "configured-demo",
                ["ConnectionStrings:Access"] = logins.Access,
                ["ConnectionStrings:Sales"] = logins.Sales,
            }
        );
        configureHost?.Invoke(builder);
        DemoComposition.AddServices(builder.Services, builder.Configuration);
        if (subdomain)
        {
            builder.Services.AddOrganizationTenancyFromSubdomain("wholesale.example.test.");
            builder.Services.AddHostFiltering(options =>
                options.UseTenantSubdomainHosts("wholesale.example.test.")
            );
        }
        else
            builder.Services.AddOrganizationTenancyFromRoute("organization");
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var app = builder.Build();
        Hosts.Add(app, logins);
        try
        {
            // As in Program: the host verifies both logins before it accepts a request.
            await ApiLogins.VerifyAsync(
                app.Configuration.GetConnectionString("Access")!,
                app.Configuration.GetConnectionString("Sales")!,
                Token
            );
            beforeContext?.Invoke(app);
            DemoComposition.ConfigureHttp(app);
            afterContext?.Invoke(app);
            DemoComposition.MapOrganizationEndpoints(
                app,
                subdomain ? "/catalog" : "/organizations/{organization}/catalog",
                subdomain ? "/tenant-identity" : "/organizations/{organization}/identity",
                subdomain ? "/stock/{sku}" : "/organizations/{organization}/stock/{sku}"
            );
            CustomerProfileEndpoints.Map(
                app,
                subdomain
                    ? "/customers/{customerId:guid}/profile"
                    : "/organizations/{organization}/customers/{customerId:guid}/profile"
            );
            MembershipEndpoints.Map(
                app,
                subdomain
                    ? "/memberships/{membershipId:guid}"
                    : "/organizations/{organization}/memberships/{membershipId:guid}"
            );
            DraftOrderEndpoints.Map(
                app,
                subdomain ? "/draft-orders" : "/organizations/{organization}/draft-orders"
            );
            await app.StartAsync(Token);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static async Task SeedAsync(string owner)
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, owner);
        foreach (string organization in new[] { "wholesale-alpha", "wholesale-beta" })
        {
            using var tenant = new TenantContextAccessor();
            tenant.Initialize(TenantContext.ForTenant(new TenantId(organization)));
            await using var sales = new SalesDbContext(options.Options, tenant);
            SalesDemoSeed.Stage(sales);
            DraftOrderAccessDemoSeed.Stage(sales);
            await sales.SaveChangesAsync(Token);
        }

        await ExecuteAsync(
            owner,
            """
            INSERT INTO inventory.stock_availability (id, organization_key, sku, available_quantity) VALUES
                (gen_random_uuid(), 'wholesale-alpha', 'DEMO-NOTEBOOK', 42),
                (gen_random_uuid(), 'wholesale-beta', 'DEMO-NOTEBOOK', 7),
                (gen_random_uuid(), 'wholesale-beta', 'BETA-ONLY', 13);
            INSERT INTO access.users (id) VALUES ('application-alpha'), ('application-beta');
            INSERT INTO access.external_identities (issuer, subject, user_id) VALUES
                ('https://identity.test', 'shared-subject', 'application-alpha'),
                ('https://other-identity.test', 'shared-subject', 'application-beta'),
                ('https://linked-identity.test', 'shared-subject', 'application-alpha');
            INSERT INTO access.organizations (id, slug) VALUES
                ('wholesale-alpha', 'north-supply'), ('wholesale-beta', 'south-supply');
            INSERT INTO access.memberships (id, organization_id, user_id, status) VALUES
                (gen_random_uuid(), 'wholesale-alpha', 'application-alpha', 1),
                (gen_random_uuid(), 'wholesale-beta', 'application-alpha', 1),
                (gen_random_uuid(), 'wholesale-beta', 'application-beta', 1);
            """
        );
    }

    // The database owner's connection for test setup, faults and inspection.
    private static string Owner(WebApplication app) =>
        Hosts.TryGetValue(app, out var logins)
            ? logins.Owner
            : throw new InvalidOperationException("The host was not started by this fixture.");

    // An order allowance is owner-provisioned business data; the HTTP login only reserves it.
    private static async Task StageAllowanceAsync(
        WebApplication app,
        decimal ceiling,
        string organization = "wholesale-alpha"
    )
    {
        await using var sales = OwnerSales(app, organization);
        SalesDemoSeed.StageOrderAllowance(sales, ceiling);
        await sales.SaveChangesAsync(Token);
    }

    // Direct module reads under row security run inside a caller-owned Sales transaction.
    private static async Task<T> InSalesTransactionAsync<T>(
        AsyncServiceScope scope,
        Func<Task<T>> read
    )
    {
        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        return await read();
    }

    // Inspects Sales as the table owner, through the ordinary tenant filters. The host's own Sales
    // login sees only policy-selected rows inside a transaction and cannot read transport tables.
    private static SalesDbContext OwnerSales(
        WebApplication app,
        string organization = "wholesale-alpha"
    )
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, Owner(app));
        var tenant = new TenantContextAccessor();
        tenant.Initialize(TenantContext.ForTenant(new TenantId(organization)));
        return new SalesDbContext(options.Options, tenant);
    }

    private static HttpRequestMessage Request(
        WebApplication app,
        string path,
        string issuer,
        bool duplicateSubject = false
    )
    {
        var claims = new List<Claim>
        {
            new("iss", issuer),
            new("sub", "shared-subject"),
            new("email", "same-person@example.test"),
        };
        if (duplicateSubject)
            claims.Add(new Claim("sub", "another-subject"));
        var identity = new ClaimsIdentity(claims, "fixture-cookie");
        var oidc = app
            .Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get("oidc");
        using var payload = JsonSerializer.SerializeToDocument(
            new
            {
                iss = issuer,
                sub = "shared-subject",
                email = "same-person@example.test",
            }
        );
        foreach (var action in oidc.ClaimActions)
            action.Run(payload.RootElement, identity, issuer);
        var principal = new ClaimsPrincipal(identity);
        var options = app
            .Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var ticket = new AuthenticationTicket(
            principal,
            CookieAuthenticationDefaults.AuthenticationScheme
        );
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(
            "Cookie",
            options.Cookie.Name + "=" + options.TicketDataFormat.Protect(ticket)
        );
        return request;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task ExecuteAsync(
        WebApplication app,
        string sql,
        params NpgsqlParameter[] parameters
    ) => ExecuteAsync(Owner(app), sql, parameters);

    private static async Task ExecuteAsync(
        string owner,
        string sql,
        params NpgsqlParameter[] parameters
    )
    {
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(Token);
    }
}
