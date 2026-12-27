using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Microsoft.Playwright.Xunit.v3;
using Npgsql;

namespace Gloaming.Samples.Wholesale.SystemTests;

// Composes: ActorIdentity and Tenancy over OIDC and cookies, with Sales RLS and Auditing.
// Protects: authenticated profile edits, antiforgery and refusal to provision unknown users.
// The tests share one AppHost and each has a browser context of its own. Only the Alpha test writes.
public sealed partial class BrowserTests(BrowserAppHost host)
    : PageTest,
        IClassFixture<BrowserAppHost>
{
    private const string AlphaProfile =
        "/organizations/north-supply/customers/10000000-0000-0000-0000-000000000001/profile";
    private const string BetaProfile =
        "/organizations/south-supply/customers/10000000-0000-0000-0000-000000000002/profile";
    private const string UsernameField = "input[name=identifier]";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact(Timeout = 120_000)]
    public async Task Member_SigningInToEditAProfile_ChangesOnlyThatProfileAndLeavesOneAuditEntry()
    {
        var token = TestContext.Current.CancellationToken;
        const string scenario = "alpha-row-security";
        BrowserAppHost.WriteProgress(scenario, "started");
        var app = host.App;
        await using var trace = await RecordTraceAsync(Context, scenario);
        Context.SetDefaultTimeout(15_000);
        var page = Page;
        Uri endpoint = app.GetEndpoint("api", "https");
        await page.GotoAsync(new Uri(endpoint, "/health").ToString()).WaitAsync(token);
        Assert.Equal(
            42,
            (await GetAsync<CatalogResponse>(page, "/organizations/north-supply/catalog"))
                .Stock
                .AvailableQuantity
        );
        foreach (string path in new[] { AlphaProfile, "/antiforgery" })
        {
            var denied = await FetchAsync(page, path);
            Assert.Equal(401, denied.Status);
            Assert.False(denied.Redirected);
        }

        await LoginAsync(page, endpoint, "alpha");
        Assert.Equal(
            new IdentityResponse(ActorKind.Human, "application-alpha"),
            await GetAsync<IdentityResponse>(page, "/identity")
        );
        Assert.Equal(
            new TenantIdentityResponse(ActorKind.Human, "application-alpha", "wholesale-alpha"),
            await GetAsync<TenantIdentityResponse>(page, "/organizations/north-supply/identity")
        );
        Assert.Equal(
            new TenantIdentityResponse(ActorKind.Human, "application-alpha", "wholesale-beta"),
            await GetAsync<TenantIdentityResponse>(page, "/organizations/south-supply/identity")
        );
        CustomerProfile original = await GetAsync<CustomerProfile>(page, AlphaProfile);
        CustomerProfile beta = await GetAsync<CustomerProfile>(page, BetaProfile);
        var edit = new ProfileEdit(
            original.AddressId,
            original.Version,
            "Browser Updated Customer",
            "Browser Updated Street"
        );
        Assert.Equal(400, (await FetchAsync(page, AlphaProfile, "PUT", edit)).Status);
        Assert.Equal(original, await GetAsync<CustomerProfile>(page, AlphaProfile));
        var protection = await GetAsync<AntiforgeryResponse>(page, "/antiforgery");
        var changed = await FetchAsync(page, AlphaProfile, "PUT", edit, protection.RequestToken);
        Assert.Equal(200, changed.Status);
        CustomerProfile expected = original with
        {
            DisplayName = edit.DisplayName,
            AddressLine = edit.AddressLine,
            Version = original.Version + 1,
        };
        Assert.Equal(
            expected,
            changed.Body.Deserialize<CustomerProfile>(JsonSerializerOptions.Web)
        );
        Assert.Equal(expected, await GetAsync<CustomerProfile>(page, AlphaProfile));
        Assert.Equal(beta, await GetAsync<CustomerProfile>(page, BetaProfile));
        Assert.Equal(
            409,
            (await FetchAsync(page, AlphaProfile, "PUT", edit, protection.RequestToken)).Status
        );
        Assert.Equal(expected, await GetAsync<CustomerProfile>(page, AlphaProfile));
        var cookies = await Context.CookiesAsync([endpoint.ToString()]);
        var identityCookie = Assert.Single(cookies, cookie => cookie.Name == "wholesale.identity");
        Assert.True(identityCookie.Secure);
        Assert.True(identityCookie.HttpOnly);
        Assert.Equal(SameSiteAttribute.Lax, identityCookie.SameSite);
        var csrfCookie = Assert.Single(cookies, cookie => cookie.Name == "wholesale.csrf");
        Assert.True(csrfCookie.Secure);
        Assert.True(csrfCookie.HttpOnly);
        Assert.Equal(SameSiteAttribute.Strict, csrfCookie.SameSite);
        await using var database = new NpgsqlConnection(
            await app.GetConnectionStringAsync("wholesale", token)
        );
        await database.OpenAsync(token);
        await using var audit = new NpgsqlCommand(
            """
            SELECT (SELECT count(*) FROM sales.audit_entries) = 1
                AND NOT has_table_privilege('wholesale_sales', 'sales.outbox_messages', 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE')
                AND EXISTS (SELECT 1 FROM sales.audit_entries WHERE tenant_key = 'wholesale-alpha'
                    AND actor_kind = 2 AND actor_key = 'application-alpha'
                    AND action = 'customer-profile.changed' AND (details->>'Version')::bigint = 2)
                AND EXISTS (SELECT 1 FROM sales.customer_profiles WHERE organization_key = 'wholesale-beta' AND version = 1)
                AND EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND usename = 'wholesale_sales')
            """,
            database
        );
        Assert.Equal(true, await audit.ExecuteScalarAsync(token));
        BrowserAppHost.WriteProgress(scenario, "assertions passed");
    }

    [Fact(Timeout = 120_000)]
    public async Task AccountWithoutAMapping_AfterSigningIn_IsForbiddenAndGetsNoUserOrIdentityLink()
    {
        var token = TestContext.Current.CancellationToken;
        const string scenario = "unmapped";
        BrowserAppHost.WriteProgress(scenario, "started");
        var app = host.App;
        await using var trace = await RecordTraceAsync(Context, scenario);
        Context.SetDefaultTimeout(15_000);
        var page = Page;
        await LoginAsync(page, app.GetEndpoint("api", "https"), "unmapped");
        foreach (string path in new[] { "/identity", "/organizations/north-supply/catalog" })
            Assert.Equal(403, (await FetchAsync(page, path)).Status);
        await using var connection = new NpgsqlConnection(
            await app.GetConnectionStringAsync("wholesale", token)
        );
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            "SELECT (SELECT count(*) FROM access.users) = 2 AND (SELECT count(*) FROM access.external_identities) = 2",
            connection
        );
        Assert.Equal(true, await command.ExecuteScalarAsync(token));
        BrowserAppHost.WriteProgress(scenario, "assertions passed");
    }

    private static async Task<BrowserTrace?> RecordTraceAsync(IBrowserContext context, string name)
    {
        string? directory = Environment.GetEnvironmentVariable("WHOLESALE_RUNTIME_RESULTS");
        if (string.IsNullOrEmpty(directory))
            return null;

        Directory.CreateDirectory(directory);
        await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true });
        return new BrowserTrace(context.Tracing, Path.Combine(directory, $"{name}.zip"));
    }

    private sealed class BrowserTrace(ITracing tracing, string path) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await tracing.StopAsync(new() { Path = path }).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception error)
                when (error is PlaywrightException or IOException or TimeoutException)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"Could not save browser trace: {error.Message}"
                );
            }
        }
    }

    private static async Task LoginAsync(IPage page, Uri endpoint, string username)
    {
        var callbacks = new List<int>();
        void ObserveCallback(object? sender, IResponse response)
        {
            if (
                new Uri(response.Url).GetLeftPart(UriPartial.Path)
                == new Uri(endpoint, "/signin-oidc").ToString()
            )
                callbacks.Add(response.Status);
        }

        page.Response += ObserveCallback;
        try
        {
            await page.GotoAsync(new Uri(endpoint, "/login").ToString()).WaitAsync(Token);
            await page.Locator(UsernameField).FillAsync(username).WaitAsync(Token);
            await page.Locator("input[name=password]")
                .FillAsync(BrowserAppHost.UserPassword)
                .WaitAsync(Token);
            Task returned = page.WaitForURLAsync(new Uri(endpoint, "/identity").ToString());
            await page.Locator("button[type=submit]").ClickAsync().WaitAsync(Token);
            await returned.WaitAsync(Token);
            Assert.Equal(302, Assert.Single(callbacks));
        }
        finally
        {
            page.Response -= ObserveCallback;
        }
    }

    private static async Task<T> GetAsync<T>(IPage page, string path)
    {
        var response = await FetchAsync(page, path);
        Assert.Equal(200, response.Status);
        return response.Body.Deserialize<T>(JsonSerializerOptions.Web)!;
    }

    private static async Task<BrowserResponse> FetchAsync(
        IPage page,
        string path,
        string method = "GET",
        object? body = null,
        string? token = null
    )
    {
        JsonElement response = await page.EvaluateAsync<JsonElement>(
                """
                async ({path, method, body, token}) => {
                    const headers = {};
                    if (body !== null) headers['Content-Type'] = 'application/json';
                    if (token !== null) headers['X-CSRF-TOKEN'] = token;
                    const response = await fetch(path, {
                        method, headers, body: body === null ? undefined : JSON.stringify(body),
                        signal: AbortSignal.timeout(15000)
                    });
                    const text = await response.text();
                    return {status: response.status, redirected: response.redirected, body: text ? JSON.parse(text) : null};
                }
                """,
                new
                {
                    path,
                    method,
                    body,
                    token,
                }
            )
            .WaitAsync(Token);
        return new BrowserResponse(
            response.GetProperty("status").GetInt32(),
            response.GetProperty("redirected").GetBoolean(),
            response.GetProperty("body")
        );
    }

    private sealed record BrowserResponse(int Status, bool Redirected, JsonElement Body);
}
