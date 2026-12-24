using System.Net;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.Api;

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
            builder.UseSetting("HTTPS_PORT", "7443")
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
            var logins = await ApiHostLogins.CreateAsync(postgres);
            await using var first = await ReplicaAsync(logins, root, "first");
            await using var second = await ReplicaAsync(logins, root, "second", prepare: false);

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

    // The second replica runs on the database that the first one prepared.
    private Task<ApiHost> ReplicaAsync(
        ApiHostLogins logins,
        DirectoryInfo root,
        string name,
        bool prepare = true
    ) =>
        ApiHost.StartAsync(
            postgres,
            logins,
            initialize: prepare,
            provision: prepare,
            configureHost: builder =>
                builder
                    .UseContentRoot(root.CreateSubdirectory(name).FullName)
                    .UseSetting("DataProtection:KeysDirectory", Path.Combine(root.FullName, "keys"))
        );
}
