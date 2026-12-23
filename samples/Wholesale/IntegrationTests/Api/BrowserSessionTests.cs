using System.Net;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Protects: the HTTP host's redirect to HTTPS, its shared data protection keys and the answer to a
// sign-out without a session. Signing out of a session needs a real provider, so the browser suite
// proves it.
public sealed class BrowserSessionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Request_OverHttpWithAKnownHttpsPort_IsRedirectedToHttps()
    {
        await using var app = await ApiHost.StartAsync(postgres, configureHost: builder =>
            builder.Configuration["HTTPS_PORT"] = "7443"
        );
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/health", Token);

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal(new Uri("https://localhost:7443/health"), response.Headers.Location);
    }

    // A redirect to the login path would sign the browser in again while the provider has its session.
    [Fact]
    public async Task SignOut_WithoutAnApplicationSession_IsUnauthorizedAndStartsNoLogin()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.SecureClient();

        using var response = await client.PostAsync("/logout", content: null, Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Two replicas are deployed at different paths, which the framework otherwise takes for two
    // applications.
    [Fact]
    public async Task DataProtection_WithASharedKeyDirectory_ReadsAnotherReplicasPayload()
    {
        var root = Directory.CreateTempSubdirectory("wholesale-keys-");
        try
        {
            await using var first = Replica(root, "first");
            await using var second = Replica(root, "second");

            string payload = first
                .Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("proof")
                .Protect("signed-in");

            Assert.Equal(
                "signed-in",
                second
                    .Services.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("proof")
                    .Unprotect(payload)
            );
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(root.FullName, "keys"), "key-*.xml"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    // Registration only: nothing connects to the named database or provider.
    private static WebApplication Replica(DirectoryInfo root, string name)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = "Testing",
                ContentRootPath = root.CreateSubdirectory(name).FullName,
            }
        );
        builder.Configuration["Oidc:Authority"] = "https://identity.test";
        builder.Configuration["Oidc:ClientId"] = "configured-demo";
        builder.Configuration["ConnectionStrings:Access"] = "Host=unused.test";
        builder.Configuration["ConnectionStrings:Sales"] = "Host=unused.test";
        builder.Configuration["DataProtection:KeysDirectory"] = Path.Combine(root.FullName, "keys");
        DemoComposition.AddServices(builder.Services, builder.Configuration);
        return builder.Build();
    }
}
