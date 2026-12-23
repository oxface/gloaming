using System.Diagnostics;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;

namespace Gloaming.Samples.Wholesale.SystemTests;

// The AppHost graph with the real identity provider, started once for the browser tests.
public sealed class BrowserAppHost : IAsyncLifetime
{
    internal const string UserPassword = "disposable-browser-user-password";
    private const string Scenario = "browser";
    private static readonly string[] LocalArguments =
    [
        "LocalDevelopment:UseDataVolume=false",
        "LocalDevelopment:UseLocalIdentityProvider=true",
    ];
    private IDistributedApplicationTestingBuilder? builder;

    internal DistributedApplication App { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        WriteProgress(Scenario, "creating AppHost");
        builder = await WholesaleTestHost.CreateAsync(LocalArguments, token);
        builder.Configuration["Parameters:postgres-password"] =
            "disposable-browser-database-password";
        builder.Configuration["Parameters:keycloak-password"] = "disposable-browser-admin-password";
        builder.Configuration["Parameters:oidc-client-secret"] = "disposable-browser-client-secret";
        builder.Configuration["Parameters:demo-user-password"] = UserPassword;
        builder.Configuration["Parameters:access-runtime-password"] =
            "browser access;\"quoted'password";
        builder.Configuration["Parameters:sales-runtime-password"] =
            "browser sales;\"quoted'password";

        var elapsed = Stopwatch.StartNew();
        WriteProgress(Scenario, "building and starting AppHost");
        App = await builder.BuildAsync(token);
        await App.StartAsync(token);
        await App.ResourceNotifications.WaitForResourceHealthyAsync("keycloak", token);
        WriteProgress(Scenario, $"Keycloak healthy after {elapsed.Elapsed:c}");
        Assert.Equal(Uri.UriSchemeHttps, App.GetEndpoint("keycloak", "http").Scheme);
        await App.ResourceNotifications.WaitForResourceHealthyAsync("api", token);
        WriteProgress(Scenario, $"API healthy after {elapsed.Elapsed:c}");
    }

    // Also runs after a failed start, so the evidence covers that too.
    public async ValueTask DisposeAsync()
    {
        WriteProgress(Scenario, "collecting evidence and stopping AppHost");
        if (App is not null)
        {
            await new RuntimeEvidence(App, Scenario).DisposeAsync();
            await App.DisposeAsync();
        }

        if (builder is not null)
            await builder.DisposeAsync();
    }

    internal static void WriteProgress(string scenario, string message)
    {
        var line = $"[{scenario}] {message}";
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        string? directory = Environment.GetEnvironmentVariable("WHOLESALE_RUNTIME_RESULTS");
        if (string.IsNullOrEmpty(directory))
            return;

        // The test runner can buffer output until completion; retain each milestone as it happens.
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "browser-progress.log"),
                $"{DateTimeOffset.UtcNow:O} {line}{Environment.NewLine}"
            );
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Could not record browser progress: {error.Message}"
            );
        }
    }
}
