extern alias Api;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.TestSupport;

// Runs the Api's Program with the test configuration. Program reads its settings before it builds
// the host, so they are host settings, which reach it as command-line arguments.
internal sealed class ApiFactory(
    ApiHostLogins logins,
    Action<IWebHostBuilder>? configureHost,
    Action<IEndpointRouteBuilder>? configureApp
) : WebApplicationFactory<Api::Program>
{
    private const string KeysDirectory = "DataProtection:KeysDirectory";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder
            .UseEnvironment("Testing")
            .UseSetting("Oidc:Authority", "https://identity.test")
            .UseSetting("Oidc:ClientId", "configured-demo")
            .UseSetting("ConnectionStrings:Access", logins.Access)
            .UseSetting("ConnectionStrings:Sales", logins.Sales)
            .UseSetting("ConnectionStrings:Inventory", logins.Inventory);
        configureHost?.Invoke(builder);
        builder.ConfigureServices(services =>
        {
            // A test that names a key directory is about the Api's own key storage.
            if (string.IsNullOrEmpty(builder.GetSetting(KeysDirectory)))
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
            if (configureApp is not null)
                services.AddSingleton<IStartupFilter>(new AppendToPipeline(configureApp));
        });
    }

    // After the Api's own pipeline, UseEndpoints adds to the endpoints that the Api routes.
    private sealed class AppendToPipeline(Action<IEndpointRouteBuilder> configureApp)
        : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                next(app);
                app.UseEndpoints(configureApp);
            };
    }
}
