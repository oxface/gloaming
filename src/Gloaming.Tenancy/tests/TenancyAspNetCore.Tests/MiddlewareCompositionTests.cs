using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.AspNetCore.Tests;

public sealed class MiddlewareCompositionTests
{
    public enum Registration
    {
        Route = 1,
        Subdomain = 2,
        CustomResolver = 3,
        ScopedFactory = 4,
    }

    public static TheoryData<Registration, bool> Compositions =>
        new()
        {
            { Registration.Route, false },
            { Registration.Route, true },
            { Registration.Subdomain, false },
            { Registration.Subdomain, true },
            { Registration.CustomResolver, false },
            { Registration.CustomResolver, true },
            { Registration.ScopedFactory, false },
            { Registration.ScopedFactory, true },
        };

    [Theory]
    [MemberData(nameof(Compositions))]
    public async Task Registration_WithEitherMiddlewareEntryPoint_AdmitsTheTenant(
        Registration registration,
        bool useNativeMiddleware
    )
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(registration, observations, useNativeMiddleware);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://acme.example.test");
        Assert.Equal(
            "tenant-alpha",
            await client.GetStringAsync("/regular/acme", TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, observations.MappingCalls["/regular/acme"]);
        Assert.Equal(1, observations.EndpointCalls["/regular/acme"]);
    }

    [Fact]
    public async Task TenantMiddleware_WithRoutingAddedByTheHost_AdmitsTheTenant()
    {
        const string path = "/regular/acme";
        var observations = new RequestObservations();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(observations);
        builder.Services.AddHttpTenantContext();
        builder.Services.AddScoped<IHttpTenantContextResolver, FixedTenantResolver>();

        await using var app = builder.Build();
        app.UseMiddleware<TenantContextMiddleware>();
        app.MapGet(path, (ITenantContextAccessor accessor) =>
        {
            observations.EndpointCalls.AddOrUpdate(path, 1, (_, count) => count + 1);
            return TestApplication.Snapshot(accessor);
        });

        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();
        Assert.Equal(
            "tenant-alpha",
            await client.GetStringAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, observations.MappingCalls[path]);
        Assert.Equal(1, observations.EndpointCalls[path]);
    }

    [Fact]
    public void RoutingGuard_AfterRepeatedRegistration_IsRegisteredOnce()
    {
        var services = new ServiceCollection();
        services.AddHttpTenantContext();
        services.AddRouteTenancy<FixtureResolver>("workspace");

        Assert.Single(services, service => service.ServiceType == typeof(MatcherPolicy));
    }

    [Fact]
    public void ResolverOrOptions_RegisteredAgainWithOtherArguments_IsRefusedNamingTheService()
    {
        var services = new ServiceCollection();
        services.AddRouteTenancy<FixtureResolver>("organization", options =>
            options.DefaultRequirement = TenantRequirement.Required
        );
        var registered = services.ToArray();

        (Action Repeated, Type Named)[] calls =
        [
            (
                () => services.AddRouteTenancy<FixtureResolver>("workspace"),
                typeof(IHttpTenantContextResolver)
            ),
            (
                () => services.AddSubdomainTenancy<FixtureResolver>("example.test"),
                typeof(IHttpTenantContextResolver)
            ),
            (
                () => services.AddHttpTenantContext<FixedTenantResolver>(),
                typeof(IHttpTenantContextResolver)
            ),
            (
                () =>
                    services.AddHttpTenantContext(options =>
                        options.DefaultRequirement = TenantRequirement.TenantlessAllowed
                    ),
                typeof(HttpTenantContextOptions)
            ),
        ];
        foreach (var (repeated, named) in calls)
        {
            var refusal = Assert.Throws<InvalidOperationException>(repeated);
            Assert.Contains(named.FullName!, refusal.Message);
            Assert.Equal(registered, services);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TenantMiddleware_WithoutTheTenancyRegistration_IsRejectedOnStartup(
        bool useNativeMiddleware
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddOptions<HttpTenantContextOptions>();
        builder.Services.AddSingleton(new RequestObservations());
        builder.Services.AddScoped<IHttpTenantContextResolver, FixtureResolver>();
        builder.Services.AddScoped<ITenantContextInitializer, TenantContextAccessor>();
        await using var app = builder.Build();
        UseTenantMiddleware(app, useNativeMiddleware);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.StartAsync(TestContext.Current.CancellationToken)
        );
        Assert.Contains("AddHttpTenantContext()", error.Message);
    }

    private static async Task<WebApplication> StartAsync(
        Registration registration,
        RequestObservations observations,
        bool useNativeMiddleware
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(observations);
        switch (registration)
        {
            case Registration.Route:
                builder.Services.AddRouteTenancy<FixtureResolver>("workspace");
                break;
            case Registration.Subdomain:
                builder.Services.AddSubdomainTenancy<FixtureResolver>("example.test");
                break;
            case Registration.CustomResolver:
                builder.Services.AddHttpTenantContext<FixedTenantResolver>();
                break;
            case Registration.ScopedFactory:
                builder.Services.AddHttpTenantContext();
                builder.Services.AddScoped<IHttpTenantContextResolver>(
                    services => new FixedTenantResolver(
                        services.GetRequiredService<RequestObservations>()
                    )
                );
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(registration));
        }

        var app = builder.Build();
        app.UseRouting();
        UseTenantMiddleware(app, useNativeMiddleware);

        app.MapGet("/regular/{workspace}", (HttpContext context, ITenantContextAccessor accessor) =>
        {
            RecordEndpoint(context);
            return TestApplication.Snapshot(accessor);
        });
        try
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        void RecordEndpoint(HttpContext context) =>
            observations.EndpointCalls.AddOrUpdate(context.Request.Path.Value!, 1, (_, count) =>
                count + 1
            );
    }

    private sealed class FixedTenantResolver(RequestObservations observations)
        : IHttpTenantContextResolver
    {
        public ValueTask<TenantContext?> ResolveAsync(
            HttpContext httpContext,
            CancellationToken cancellationToken
        )
        {
            observations.MappingCalls.AddOrUpdate(httpContext.Request.Path.Value!, 1, (_, count) =>
                count + 1
            );
            return ValueTask.FromResult<TenantContext?>(
                TenantContext.ForTenant(new TenantId("tenant-alpha"))
            );
        }
    }

    private static void UseTenantMiddleware(WebApplication app, bool useNativeMiddleware)
    {
        if (useNativeMiddleware)
            app.UseMiddleware<TenantContextMiddleware>();
        else
            app.UseHttpTenantContext();
    }
}
