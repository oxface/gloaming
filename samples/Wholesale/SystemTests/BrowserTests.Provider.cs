using System.Security.Claims;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Gloaming.Samples.Wholesale.Orchestration.Logto;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;

namespace Gloaming.Samples.Wholesale.SystemTests;

// Composes: the Api's OIDC sign-in with the provisioned identity provider.
// Protects: the claims that the Api receives, registration closed by the server, and provisioning
// that a later AppHost start can repeat.
public sealed partial class BrowserTests
{
    [Fact(Timeout = 120_000)]
    public async Task IdentityCookie_AfterLogin_HoldsTheRequestedProviderClaims()
    {
        var token = TestContext.Current.CancellationToken;
        const string scenario = "claims";
        BrowserAppHost.WriteProgress(scenario, "started");
        await using var trace = await RecordTraceAsync(Context, scenario);
        Context.SetDefaultTimeout(15_000);
        Uri endpoint = host.App.GetEndpoint("api", "https");
        await LoginAsync(Page, endpoint, "alpha");

        ClaimsPrincipal alpha = await ReadIdentityCookieAsync(endpoint).WaitAsync(token);

        Assert.Equal(
            new Uri(host.App.GetEndpoint("logto", "http"), "/oidc").ToString(),
            Assert.Single(alpha.FindAll("iss")).Value
        );
        Assert.Equal(
            "20000000-0000-0000-0000-000000000001",
            Assert.Single(alpha.FindAll("sub")).Value
        );
        Assert.Equal("alpha@example.test", Assert.Single(alpha.FindAll("email")).Value);
        Assert.Equal("wholesale-manager", Assert.Single(alpha.FindAll("roles")).Value);
        BrowserAppHost.WriteProgress(scenario, "assertions passed");
    }

    [Fact(Timeout = 120_000)]
    public async Task Registration_SentPastTheSignInPage_IsForbiddenByTheProvider()
    {
        var token = TestContext.Current.CancellationToken;
        const string scenario = "registration";
        BrowserAppHost.WriteProgress(scenario, "started");
        await using var trace = await RecordTraceAsync(Context, scenario);
        Context.SetDefaultTimeout(15_000);
        Uri endpoint = host.App.GetEndpoint("api", "https");
        await Page.GotoAsync(new Uri(endpoint, "/login").ToString()).WaitAsync(token);
        await Page.Locator(UsernameField).WaitForAsync().WaitAsync(token);

        // The requests of Logto's own registration page. It has no password step, because Logto
        // looks new passwords up on the internet and refuses the account before it misses one.
        JsonElement answers = await Page.EvaluateAsync<JsonElement>(
                """
                async () => {
                    const send = async (method, path, body) => {
                        const response = await fetch('/api/experience' + path, {
                            method, headers: {'Content-Type': 'application/json'},
                            body: JSON.stringify(body), signal: AbortSignal.timeout(15000)
                        });
                        const text = await response.text();
                        return [response.status, text ? JSON.parse(text).code : null].join(' ').trim();
                    };
                    return [
                        await send('PUT', '', {interactionEvent: 'Register'}),
                        await send('POST', '/profile', {type: 'username', value: 'intruder'}),
                        await send('POST', '/identification', {})
                    ];
                }
                """
            )
            .WaitAsync(token);

        Assert.Equal(["204", "204", "403 auth.forbidden"], answers.Deserialize<string[]>()!);
        BrowserAppHost.WriteProgress(scenario, "assertions passed");
    }

    // A kept volume holds what the first run created. The second run writes the same values.
    [Fact(Timeout = 60_000)]
    public async Task Provisioning_RunASecondTime_ReusesUsersRoleAndClient()
    {
        var token = TestContext.Current.CancellationToken;
        var app = host.App;
        LogtoClient first = await app
            .Services.GetRequiredService<DistributedApplicationModel>()
            .Resources.OfType<LogtoProvisioningResource>()
            .Single()
            .Client.WaitAsync(token);
        using var provisioner = new LogtoProvisioner(
            Address("logto", "http"),
            Address("logto", "admin"),
            NullLogger.Instance
        );

        await provisioner.SignInAsync(
            (await app.GetConnectionStringAsync("logto-db", token))!,
            token
        );
        // Logto refuses a second user or role of the same name, so only the client could be another.
        LogtoClient second = await provisioner.ProvisionAsync(
            Address("api", "https"),
            BrowserAppHost.UserPassword,
            token
        );

        Assert.Equal(first, second);

        string Address(string resource, string endpoint) =>
            app.GetEndpoint(resource, endpoint).GetLeftPart(UriPartial.Authority);
    }

    // The Api has no endpoint that shows claims, so this reads its cookie as the Api does: with the
    // key ring in the user's profile and the Api's application name.
    private async Task<ClaimsPrincipal> ReadIdentityCookieAsync(Uri endpoint)
    {
        var cookies = await Context.CookiesAsync([endpoint.ToString()]);
        var request = new DefaultHttpContext();
        request.Request.Headers.Cookie = string.Join(
            "; ",
            cookies.Select(cookie => $"{cookie.Name}={cookie.Value}")
        );
        string value = new ChunkingCookieManager().GetRequestCookie(request, "wholesale.identity")!;
        await using var services = new ServiceCollection()
            .AddDataProtection()
            .SetApplicationName("Gloaming.Samples.Wholesale.Api")
            .Services.BuildServiceProvider();
        var format = new TicketDataFormat(
            services
                .GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(
                    "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    "v2"
                )
        );
        AuthenticationTicket? ticket = format.Unprotect(value);
        Assert.NotNull(ticket);
        return ticket.Principal;
    }
}
