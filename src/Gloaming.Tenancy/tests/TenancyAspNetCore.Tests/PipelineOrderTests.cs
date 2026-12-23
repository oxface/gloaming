using System.Collections.Concurrent;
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
    public async Task Routing_AfterTheTenantMiddleware_IsRejectedBeforeResolutionOrEndpoint(
        string path
    )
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
    public async Task UnmatchedRequest_InEitherPipelineOrder_IsNotFoundWithoutResolution(
        bool misordered
    )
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
    public async Task SelectedEndpoint_InAnOrderedPipeline_IsAdmittedWithItsTenant()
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
    public async Task ReExecution_AfterAnUnmatchedRequest_EstablishesTheContext()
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
    public async Task ReExecution_RegisteredAfterTheTenantMiddleware_IsRejectedBeforeItsEndpoint()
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

    public enum ReExecution
    {
        StatusCodePages = 1,
        StatusCodePagesInNewScope = 2,
        ExceptionHandler = 3,
        ExceptionHandlerInNewScope = 4,
    }

    [Theory]
    [InlineData(ReExecution.StatusCodePages, "/optional")]
    [InlineData(ReExecution.StatusCodePagesInNewScope, "/optional")]
    [InlineData(ReExecution.ExceptionHandler, "/optional")]
    [InlineData(ReExecution.ExceptionHandlerInNewScope, "/optional")]
    [InlineData(ReExecution.StatusCodePages, "/scope/beta")]
    [InlineData(ReExecution.ExceptionHandlerInNewScope, "/scope/beta")]
    public async Task ReExecution_AfterEstablishment_KeepsTheFirstContextWithoutResolvingAgain(
        ReExecution reExecution,
        string target
    )
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, ReExecuting(reExecution, target));
        using var client = app.GetTestClient();
        string first = FirstPass(reExecution, "/scope-");
        using var response = await client.GetAsync(
            first + "/acme",
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ReExecutedStatus(reExecution), response.StatusCode);
        Assert.Equal(
            "tenant-alpha",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal((first + "/acme", 1), Single(observations.MappingCalls));
        // A fresh error scope receives the first context without constructing another resolver.
        Assert.Equal(1, observations.ResolverInstances);
        Assert.Equal(1, observations.EndpointCalls[first + "/acme"]);
        Assert.Equal(1, observations.EndpointCalls[target]);
    }

    [Theory]
    [InlineData(ReExecution.StatusCodePages)]
    [InlineData(ReExecution.StatusCodePagesInNewScope)]
    [InlineData(ReExecution.ExceptionHandler)]
    [InlineData(ReExecution.ExceptionHandlerInNewScope)]
    public async Task SecondTenant_InitializedDuringReExecution_IsRejected(ReExecution reExecution)
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, ReExecuting(reExecution, "/rebind"));
        using var client = app.GetTestClient();
        string first = FirstPass(reExecution, "/scope-") + "/acme";
        using var response = await client.GetAsync(first, TestContext.Current.CancellationToken);
        Assert.Equal(ReExecutedStatus(reExecution), response.StatusCode);
        Assert.Equal(
            "rejected tenant-alpha",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal((first, 1), Single(observations.MappingCalls));
        Assert.Equal(1, observations.EndpointCalls["/rebind"]);
    }

    [Theory]
    [InlineData(ReExecution.StatusCodePages)]
    [InlineData(ReExecution.StatusCodePagesInNewScope)]
    [InlineData(ReExecution.ExceptionHandler)]
    [InlineData(ReExecution.ExceptionHandlerInNewScope)]
    public async Task RequiredEndpoint_ReExecutedAfterATenantlessFirstPass_IsRejected(
        ReExecution reExecution
    )
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, ReExecuting(reExecution, "/scope"));
        using var client = app.GetTestClient();
        string first = FirstPass(reExecution, "/optional-");
        Task request = client.GetAsync(first, TestContext.Current.CancellationToken);
        if (reExecution is ReExecution.ExceptionHandler or ReExecution.ExceptionHandlerInNewScope)
            // A failing error path makes the native handler rethrow the original exception.
            await Assert.ThrowsAsync<InvalidDataException>(() => request);
        else
            await Assert.ThrowsAsync<TenantRequiredException>(() => request);
        Assert.Equal((first, 1), Single(observations.MappingCalls));
        Assert.Equal((first, 1), Single(observations.EndpointCalls));
    }

    // The handler re-executes the pipeline in a fresh scope. The error endpoint's empty 500 then
    // makes status-code pages re-execute it again, still in that scope.
    [Fact]
    public async Task ReExecution_TwiceInOneFreshErrorScope_KeepsTheFirstContext()
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, app =>
        {
            app.UseExceptionHandler(
                new ExceptionHandlerOptions
                {
                    ExceptionHandlingPath = "/empty-error",
                    CreateScopeForErrors = true,
                }
            );
            app.UseStatusCodePagesWithReExecute("/optional");
            Ordered(app);
        });
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(
            "/scope-fault/acme",
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(
            "tenant-alpha",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal(("/scope-fault/acme", 1), Single(observations.MappingCalls));
        Assert.Equal(1, observations.EndpointCalls["/scope-fault/acme"]);
        Assert.Equal(1, observations.EndpointCalls["/empty-error"]);
        Assert.Equal(1, observations.EndpointCalls["/optional"]);
    }

    [Fact]
    public async Task ShortCircuitEndpoint_NotSelectedByRouting_LeavesTheSelectedEndpointAdmitted()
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
    public async Task RequiredEndpoint_WithNativeShortCircuit_IsRejectedBeforeExecution(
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
    public async Task ShortCircuitEndpoint_AllowingTenantless_RunsWithoutResolvingATenant(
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

    // Routing short-circuits on the interface, whichever type implements it.
    [Fact]
    public async Task RequiredEndpoint_WithACustomShortCircuitMetadataType_IsRejectedBeforeExecution()
    {
        var observations = new RequestObservations();
        await using var app = await StartAsync(observations, Ordered);
        using var client = app.GetTestClient();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetAsync("/short/own-metadata", TestContext.Current.CancellationToken)
        );
        Assert.Empty(observations.MappingCalls);
        Assert.Empty(observations.EndpointCalls);
    }

    [Fact]
    public async Task ShortCircuitPrefix_ThatRequiresATenant_IsRejectedInsteadOfReturningItsStatus()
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
    public async Task ShortCircuitPrefix_AllowingTenantless_ReturnsItsStatusWithoutResolution()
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

    private sealed class OwnShortCircuit : IShortCircuitMetadata
    {
        public int? StatusCode => null;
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

    // Re-executing middleware registered before routing, as the README recommends.
    private static Action<WebApplication> ReExecuting(ReExecution reExecution, string target) =>
        app =>
        {
            switch (reExecution)
            {
                case ReExecution.StatusCodePages:
                case ReExecution.StatusCodePagesInNewScope:
                    app.UseStatusCodePagesWithReExecute(
                        target,
                        createScopeForStatusCodePages: reExecution
                            == ReExecution.StatusCodePagesInNewScope
                    );
                    break;
                default:
                    app.UseExceptionHandler(
                        new ExceptionHandlerOptions
                        {
                            ExceptionHandlingPath = target,
                            CreateScopeForErrors =
                                reExecution == ReExecution.ExceptionHandlerInNewScope,
                        }
                    );
                    break;
            }

            Ordered(app);
        };

    // An empty 404 triggers status-code pages; an endpoint exception triggers the handler.
    private static string FirstPass(ReExecution reExecution, string prefix) =>
        prefix
        + (
            reExecution is ReExecution.StatusCodePages or ReExecution.StatusCodePagesInNewScope
                ? "missing"
                : "fault"
        );

    private static HttpStatusCode ReExecutedStatus(ReExecution reExecution) =>
        reExecution is ReExecution.StatusCodePages or ReExecution.StatusCodePagesInNewScope
            ? HttpStatusCode.NotFound
            : HttpStatusCode.InternalServerError;

    private static (string Path, int Count) Single(ConcurrentDictionary<string, int> calls)
    {
        KeyValuePair<string, int> call = Assert.Single(calls);
        return (call.Key, call.Value);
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
        app.MapGet("/scope-missing/{workspace?}", Missing);
        app.MapGet("/scope-fault/{workspace?}", Fault);
        app.MapGet("/optional-missing/{workspace?}", Missing).AllowTenantless();
        app.MapGet("/optional-fault/{workspace?}", Fault).AllowTenantless();
        app.MapGet("/empty-error", (HttpContext context) =>
            {
                Record(context);
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            })
            .AllowTenantless();
        app.MapGet("/rebind", Rebind).AllowTenantless();
        app.MapGet("/short/default/selected", Read).AllowTenantless();
        app.MapGet("/short/default/{workspace?}", Unpublished).ShortCircuit();
        app.MapGet("/short/required/{workspace?}", Unpublished).RequireTenant().ShortCircuit();
        app.MapGet("/short/tenantless", Unpublished).AllowTenantless().ShortCircuit();
        app.MapGet("/short/own-metadata", Unpublished).WithMetadata(new OwnShortCircuit());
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

        IResult Missing(HttpContext context)
        {
            Record(context);
            return Results.NotFound();
        }

        IResult Fault(HttpContext context)
        {
            Record(context);
            throw new InvalidDataException("Endpoint fault after tenant establishment.");
        }

        // Endpoint code that tries to publish another tenant in the same request.
        string Rebind(
            HttpContext context,
            ITenantContextInitializer initializer,
            ITenantContextAccessor accessor
        )
        {
            Record(context);
            try
            {
                initializer.Initialize(TenantContext.ForTenant(new TenantId("tenant-beta")));
                return "rebound " + TestApplication.Snapshot(accessor);
            }
            catch (InvalidOperationException exception)
                when (exception.Message == "Tenant context has already been initialized.")
            {
                return "rejected " + TestApplication.Snapshot(accessor);
            }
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
