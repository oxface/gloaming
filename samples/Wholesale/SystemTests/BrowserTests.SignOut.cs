using Aspire.Hosting.Testing;
using Gloaming.Samples.Wholesale.Api;
using Microsoft.Playwright;

namespace Gloaming.Samples.Wholesale.SystemTests;

// Composes: ActorIdentity over OIDC and cookies.
// Protects: sign-out from the application and the identity provider.
public sealed partial class BrowserTests
{
    [Fact(Timeout = 240_000)]
    public async Task SignOut_AfterLogin_EndsTheApplicationAndProviderSessions()
    {
        const string scenario = "sign-out";
        WriteProgress(scenario, "creating AppHost");
        await using var builder = await CreateBuilderAsync(TestContext.Current.CancellationToken);
        await using var app = await StartAndInitializeAsync(builder, scenario);
        await using var evidence = new RuntimeEvidence(app, scenario);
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
            .WaitAsync(Token);
        await signedOut.WaitAsync(Token);

        Assert.Equal(401, (await FetchAsync(page, "/identity")).Status);
        // The provider asks for credentials again, so its session ended too.
        await page.GotoAsync(new Uri(endpoint, "/login").ToString()).WaitAsync(Token);
        await Assertions.Expect(page.Locator("#username")).ToBeVisibleAsync().WaitAsync(Token);
        WriteProgress(scenario, "assertions passed; collecting evidence and stopping AppHost");
    }
}
