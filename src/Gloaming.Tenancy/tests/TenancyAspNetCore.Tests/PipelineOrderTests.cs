using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.AspNetCore.Tests;

public sealed class PipelineOrderTests
{
    [Theory]
    [InlineData("/scope/acme")]
    [InlineData("/optional")]
    [InlineData("/controller/optional")]
    public async Task RoutingAfterEstablishmentFailsBeforeAdmissionOrEndpoint(string path)
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, Misordered);
        using var client = app.GetTestClient();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Contains("UseHttpTenantContext() after UseRouting()", exception.Message);
        Assert.Empty(observations.MappingCalls);
        Assert.Empty(observations.EndpointCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnmatchedRequestIsUnaffectedByOrder(bool misordered)
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, misordered ? Misordered : Ordered);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(
            "/unmatched",
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(observations.MappingCalls);
    }

    [Fact]
    public async Task OrderedPipelineAdmitsSelectedEndpoint()
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, Ordered);
        using var client = app.GetTestClient();
        Assert.Equal(
            "tenant-alpha",
            await client.GetStringAsync("/scope/acme", TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, observations.MappingCalls["/scope/acme"]);
    }

    [Fact]
    public async Task ReExecutionAfterUnmatchedRequestStillEstablishes()
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, app =>
        {
            app.UseStatusCodePagesWithReExecute("/optional");
            Ordered(app);
        });
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(
            "/unmatched",
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(
            "tenantless",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, observations.MappingCalls["/optional"]);
    }

    [Fact]
    public async Task ReExecutionAfterEstablishmentFailsBeforeSecondEndpoint()
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, app =>
        {
            Ordered(app);
            app.UseStatusCodePagesWithReExecute("/optional");
        });
        using var client = app.GetTestClient();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetAsync("/missing", TestContext.Current.CancellationToken)
        );
        Assert.Contains("UseStatusCodePagesWithReExecute()", exception.Message);
        Assert.Equal(1, observations.EndpointCalls["/missing"]);
        Assert.False(observations.EndpointCalls.ContainsKey("/optional"));
    }

    [Fact]
    public async Task ShortCircuitCandidateThatRoutingDoesNotSelectIsIgnored()
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, Ordered);
        using var client = app.GetTestClient();
        Assert.Equal(
            "tenantless",
            await client.GetStringAsync(
                "/short/default/selected",
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(1, observations.MappingCalls["/short/default/selected"]);
    }

    [Theory]
    [InlineData(TenantRequirement.Required, "/short/default/acme")]
    [InlineData(TenantRequirement.Required, "/short/required/acme")]
    [InlineData(TenantRequirement.TenantlessAllowed, "/short/required/acme")]
    public async Task ShortCircuitCannotSkipRequiredTenant(
        TenantRequirement defaultRequirement,
        string path
    )
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, Ordered, defaultRequirement);
        using var client = app.GetTestClient();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Contains("short-circuits routing", exception.Message);
        Assert.Empty(observations.MappingCalls);
        Assert.Empty(observations.EndpointCalls);
    }

    [Theory]
    [InlineData(TenantRequirement.Required, "/short/tenantless")]
    [InlineData(TenantRequirement.TenantlessAllowed, "/short/default/acme")]
    public async Task TenantlessShortCircuitRunsWithoutEstablishment(
        TenantRequirement defaultRequirement,
        string path
    )
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, Ordered, defaultRequirement);
        using var client = app.GetTestClient();
        Assert.Equal(
            "unpublished",
            await client.GetStringAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Empty(observations.MappingCalls);
        Assert.Equal(1, observations.EndpointCalls[path]);
    }

    [Fact]
    public async Task RequiredShortCircuitPrefixIsRejectedBeforeReturningItsStatus()
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, Ordered);
        using var client = app.GetTestClient();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetAsync(
                "/short-prefix/required/resource",
                TestContext.Current.CancellationToken
            )
        );
        Assert.Contains("short-circuits routing", exception.Message);
        Assert.Empty(observations.MappingCalls);
    }

    [Fact]
    public async Task TenantlessShortCircuitPrefixReturnsItsStatusWithoutResolution()
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, Ordered);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(
            "/short-prefix/tenantless/resource",
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(observations.MappingCalls);
    }

    private static void Ordered(WebApplication app)
    {
        app.UseRouting();
        app.UseHttpTenantContext();
    }

    private static void Misordered(WebApplication app)
    {
        app.UseHttpTenantContext();
        app.UseRouting();
    }

    private static async Task<WebApplication> StartAsync(
        RequestObservations observations,
        Action<WebApplication> pipeline,
        TenantRequirement defaultRequirement = TenantRequirement.Required
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = "Testing" }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(TenantController).Assembly);
        builder.Services.AddSingleton(observations);
        builder.Services.AddRouteTenancy<FixtureResolver>("workspace", options =>
            options.DefaultRequirement = defaultRequirement
        );
        var app = builder.Build();
        pipeline(app);
        app.MapGet("/scope/{workspace?}", Read);
        app.MapGet("/optional/{workspace?}", Read).AllowTenantless();
        app.MapGet("/missing", (HttpContext context) =>
            {
                Record(context);
                return Results.NotFound();
            })
            .AllowTenantless();
        app.MapGet("/short/default/selected", Read).AllowTenantless();
        app.MapGet("/short/default/{workspace?}", Unpublished).ShortCircuit();
        app.MapGet("/short/required/{workspace?}", Unpublished).RequireTenant().ShortCircuit();
        app.MapGet("/short/tenantless", Unpublished).AllowTenantless().ShortCircuit();
        app.MapShortCircuit(StatusCodes.Status204NoContent, "/short-prefix/required");
        app.MapShortCircuit(StatusCodes.Status204NoContent, "/short-prefix/tenantless")
            .AllowTenantless();
        app.MapControllers();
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

        string Read(HttpContext context, ITenantContextAccessor accessor)
        {
            Record(context);
            return TestApplication.Snapshot(accessor);
        }

        string Unpublished(HttpContext context)
        {
            Record(context);
            return TestApplication.IsPublished(context) ? "published" : "unpublished";
        }

        void Record(HttpContext context) =>
            observations.EndpointCalls.AddOrUpdate(context.Request.Path.Value!, 1, (_, count) =>
                count + 1
            );
    }
}
