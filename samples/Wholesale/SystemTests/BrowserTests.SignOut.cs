using Aspire.Hosting.Testing;
using Gloaming.Samples.Wholesale.Api;
using Microsoft.Playwright;

namespace Gloaming.Samples.Wholesale.SystemTests;

// Composes: ActorIdentity over OIDC and cookies.
// Protects: sign-out from the application and the identity provider.
public sealed partial class BrowserTests
{
    [Fact(Timeout = 120_000)]
    public async Task SignOut_AfterLogin_EndsTheApplicationAndProviderSessions()
    {
        var token = TestContext.Current.CancellationToken;
        const string scenario = "sign-out";
        BrowserAppHost.WriteProgress(scenario, "started");
        var app = host.App;
        await using var trace = await RecordTraceAsync(Context, scenario);
        Context.SetDefaultTimeout(15_000);
        var page = Page;
        Uri endpoint = app.GetEndpoint("api", "https");
        await LoginAsync(page, endpoint, "alpha");
        var protection = await GetAsync<AntiforgeryResponse>(page, "/antiforgery");

        // A browser navigates to the provider, so the sign-out is a form post, not a fetch.
        Task signedOut = page.WaitForURLAsync(new Uri(endpoint, "/health").ToString());
        await page.EvaluateAsync(
                """
                token => {
                    const form = document.createElement('form');
                    form.method = 'post';
                    form.action = '/logout';
                    const field = document.createElement('input');
                    field.name = '__RequestVerificationToken';
                    field.value = token;
                    form.append(field);
                    document.body.append(form);
                    form.submit();
                }
                """,
                protection.RequestToken
            )
            .WaitAsync(token);
        await signedOut.WaitAsync(token);

        Assert.Equal(401, (await FetchAsync(page, "/identity")).Status);
        // The provider asks for credentials again, so its session ended too.
        await page.GotoAsync(new Uri(endpoint, "/login").ToString()).WaitAsync(token);
        await Assertions.Expect(page.Locator(UsernameField)).ToBeVisibleAsync().WaitAsync(token);
        BrowserAppHost.WriteProgress(scenario, "assertions passed");
    }
}
