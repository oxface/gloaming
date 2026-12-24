using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Gloaming.Samples.Wholesale.TestSupport;

// The Api's own Program on a seeded database of its own. Its three restricted logins are the only
// ones it holds; Owner is the table owner's connection, for test setup, faults and inspection.
internal sealed class ApiHost(ApiFactory factory, ApiHostLogins logins) : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal IServiceProvider Services => factory.Services;
    internal string Owner => logins.Owner;

    // configureHost runs after the Api's own registrations, configureApp after Program has composed
    // its pipeline.
    internal static async Task<ApiHost> StartAsync(
        PostgreSqlFixture postgres,
        ApiHostLogins? logins = null,
        bool initialize = true,
        bool provision = true,
        Action<IWebHostBuilder>? configureHost = null,
        Action<IEndpointRouteBuilder>? configureApp = null
    )
    {
        logins ??= await ApiHostLogins.CreateAsync(postgres);
        if (initialize)
        {
            await DemoSetup.MigrateAsync(logins.Owner, Token);
            await SeedAsync(logins.Owner);
        }

        if (provision)
            await ApiLogins.CreateAsync(
                logins.Owner,
                logins.Access,
                logins.Sales,
                logins.Inventory,
                Token
            );

        var factory = new ApiFactory(logins, configureHost, configureApp);
        try
        {
            factory.StartServer();
            return new(factory, logins);
        }
        catch
        {
            await factory.DisposeAsync();
            throw;
        }
    }

    private static async Task SeedAsync(string owner)
    {
        foreach (string organization in new[] { "wholesale-alpha", "wholesale-beta" })
        {
            await using var sales = SalesComposition.OwnerContext(owner, organization);
            SalesDemoSeed.Stage(sales);
            DraftOrderAccessDemoSeed.Stage(sales);
            await sales.SaveChangesAsync(Token);
        }

        await Sql.ExecuteAsync(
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
            """,
            Token
        );
    }

    public ValueTask DisposeAsync() => factory.DisposeAsync();

    // Unlike the factory's CreateClient, follows no redirect and keeps no cookies.
    internal HttpClient GetTestClient() => factory.Server.CreateClient();

    internal HttpClient SecureClient()
    {
        var client = GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        return client;
    }

    internal HttpRequestMessage Request(string path, string issuer, bool duplicateSubject = false)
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
        var oidc = Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("oidc");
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
        var options = Services
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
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

    internal async Task<ProtectedSession> IssueTokenAsync(
        HttpClient client,
        string issuer = "https://identity.test"
    )
    {
        using var request = Request("/antiforgery", issuer);
        using var response = await client.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        string cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        return new ProtectedSession(
            Assert.Single(request.Headers.GetValues("Cookie")),
            cookie.Split(';')[0],
            (await response.Content.ReadFromJsonAsync<AntiforgeryResponse>(Token))!.RequestToken
        );
    }

    internal Task ExecuteAsync(string sql, params NpgsqlParameter[] parameters) =>
        Sql.ExecuteAsync(Owner, sql, Token, parameters);

    // Inspects Sales as the table owner, through the ordinary tenant filters. The host's own Sales
    // login sees only policy-selected rows inside a transaction and cannot read transport tables.
    internal SalesDbContext OwnerSales(string organization = "wholesale-alpha") =>
        SalesComposition.OwnerContext(Owner, organization);

    // An order allowance is owner-provisioned business data; the HTTP login only reserves it.
    internal async Task StageAllowanceAsync(
        decimal ceiling,
        string organization = "wholesale-alpha"
    )
    {
        await using var sales = OwnerSales(organization);
        SalesDemoSeed.StageOrderAllowance(sales, ceiling);
        await sales.SaveChangesAsync(Token);
    }

    // Direct module reads under row security run inside a caller-owned Sales transaction.
    internal static async Task<T> InSalesTransactionAsync<T>(
        AsyncServiceScope scope,
        Func<Task<T>> read
    )
    {
        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        return await read();
    }
}
