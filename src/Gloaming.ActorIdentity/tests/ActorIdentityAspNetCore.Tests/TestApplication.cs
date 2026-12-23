using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Gloaming.ActorIdentity.AspNetCore.Tests;

internal static class TestApplication
{
    internal const string ErrorPath = "/error";
    internal const string ObservedErrorPath = "/error-observed";
    internal const string EmptyErrorPath = "/error-empty";

    internal static async Task<WebApplication> StartAsync(
        RequestObservations observations,
        bool fallbackPolicy = true,
        string? replacePrincipalAt = null,
        ReExecutionTests.ReExecution? reExecution = null,
        string reExecutionPath = ErrorPath,
        bool customInnerEvaluator = false
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = "Testing" }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder
            .Services.AddAuthentication("cookie")
            .AddCookie("cookie")
            .AddScheme<AuthenticationSchemeOptions, SecondaryAuthenticationHandler>(
                "secondary",
                _ => { }
            );
        builder.Services.AddAuthorization(options =>
        {
            if (fallbackPolicy)
                options.FallbackPolicy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build();
            options.AddPolicy("ObserveActor", policy =>
                policy.RequireAuthenticatedUser().AddRequirements(new ObserveActorRequirement())
            );
            options.AddPolicy("Selected", policy =>
                policy
                    .AddAuthenticationSchemes("secondary")
                    .RequireAuthenticatedUser()
                    .AddRequirements(new ObserveActorRequirement())
            );
            options.AddPolicy("Permissive", policy =>
                policy.RequireAssertion(_ => true).AddRequirements(new ObserveActorRequirement())
            );
            options.AddPolicy("DeniedPermission", policy =>
                policy
                    .RequireAuthenticatedUser()
                    .RequireClaim("permission", "change")
                    .AddRequirements(new ObserveActorRequirement())
            );
        });
        builder.Services.AddControllers().AddApplicationPart(typeof(SelectedController).Assembly);
        builder.Services.AddSingleton(observations);
        builder.Services.AddScoped<IAuthorizationHandler, ObserveActorHandler>();
        builder.Services.AddHttpActorContext<FixtureResolver>();
        if (customInnerEvaluator)
            // The README's recipe: wrap a custom inner evaluator after the helper, whose own
            // IPolicyEvaluator registration every other test application uses.
            builder.Services.AddTransient<IPolicyEvaluator>(
                provider => new ActorContextPolicyEvaluator(
                    new ObservingPolicyEvaluator(
                        provider.GetRequiredService<IAuthorizationService>(),
                        observations
                    ),
                    provider.GetRequiredService<IHttpActorContextResolver>(),
                    provider.GetRequiredService<IActorContextInitializer>()
                )
            );
        var app = builder.Build();
        switch (reExecution)
        {
            case ReExecutionTests.ReExecution.StatusCodePages:
            case ReExecutionTests.ReExecution.StatusCodePagesInNewScope:
                app.UseStatusCodePagesWithReExecute(
                    reExecutionPath,
                    createScopeForStatusCodePages: reExecution
                        == ReExecutionTests.ReExecution.StatusCodePagesInNewScope
                );
                break;
            case ReExecutionTests.ReExecution.ExceptionHandler:
            case ReExecutionTests.ReExecution.ExceptionHandlerInNewScope:
                app.UseExceptionHandler(
                    new ExceptionHandlerOptions
                    {
                        ExceptionHandlingPath = reExecutionPath,
                        CreateScopeForErrors =
                            reExecution == ReExecutionTests.ReExecution.ExceptionHandlerInNewScope,
                    }
                );
                break;
            case ReExecutionTests.ReExecution.StatusCodePagesAroundExceptionHandlerInNewScope:
                // The exception handler's fresh scope renders an empty 500, which status-code
                // pages then re-executes in the request's original scope.
                app.UseStatusCodePagesWithReExecute(reExecutionPath);
                app.UseExceptionHandler(
                    new ExceptionHandlerOptions
                    {
                        ExceptionHandlingPath = EmptyErrorPath,
                        CreateScopeForErrors = true,
                    }
                );
                break;
        }

        if (reExecution is not null)
            // A failing error path makes the native exception handler rethrow the original
            // exception, so report the error path's own failure in the response instead.
            app.Use(
                async (context, next) =>
                {
                    try
                    {
                        await next(context);
                    }
                    catch (InvalidOperationException exception)
                        when (context.Request.Path == reExecutionPath)
                    {
                        await context.Response.WriteAsync(
                            "rejected: " + exception.Message,
                            CancellationToken.None
                        );
                    }
                }
            );

        app.Use(
            async (context, next) =>
            {
                try
                {
                    await next(context);
                }
                catch (HttpActorResolutionException)
                {
                    context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                    await context.Response.WriteAsync(
                        "consumer mapping rejection",
                        CancellationToken.None
                    );
                }
                catch (OperationCanceledException)
                    when (context.RequestAborted.IsCancellationRequested)
                {
                    observations.CancellationObserved.TrySetResult(IsPublished(context));
                    throw;
                }
                catch (Exception)
                {
                    observations.FailurePublished = IsPublished(context);
                    throw;
                }
            }
        );
        app.UseRouting();
        app.UseAuthentication();
        app.Use(
            (context, next) =>
            {
                observations.BeforeActor?.Invoke(context);
                return next(context);
            }
        );
        app.UseAuthorization();
        if (replacePrincipalAt is not null)
            app.Use(
                async (context, next) =>
                {
                    if (context.Request.Path == replacePrincipalAt)
                    {
                        observations.BeforeReplacement = Snapshot(
                            context.RequestServices.GetRequiredService<IActorContextAccessor>()
                        );
                        context.User = new ClaimsPrincipal(
                            new ClaimsIdentity([new Claim("sub", "external-beta")], "replacement")
                        );
                    }

                    await next(context);
                }
            );

        app.UseHttpActorContext();
        app.MapGet("/protected", Read).RequireAuthorization();
        app.MapGet("/fallback", Read);
        app.MapGet("/public", Read).AllowAnonymous();
        app.MapGet("/permissive", Read).RequireAuthorization("Permissive");
        app.MapGet("/selected", Read).RequireAuthorization("Selected");
        app.MapGet("/forbidden", Read).RequireAuthorization("DeniedPermission");
        app.MapGet("/cancel", Read).RequireAuthorization();
        app.MapGet("/fault", Fault);
        app.MapGet("/fault-observed", Fault).RequireAuthorization("Permissive");
        app.MapGet("/absent", Absent);
        app.MapGet("/absent-observed", Absent).RequireAuthorization("Permissive");
        app.MapGet(ErrorPath, Read);
        app.MapGet(ObservedErrorPath, Read).RequireAuthorization("Permissive");
        app.MapGet(EmptyErrorPath, (HttpContext context, IActorContextAccessor accessor) =>
        {
            _ = Read(context, accessor);
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        });
        app.MapGet("/overlap", async (HttpContext context, IActorContextAccessor accessor) =>
            {
                if (Interlocked.Increment(ref observations.OverlappingRequests) == 2)
                    observations.BothRequestsEntered.TrySetResult();
                await observations.BothRequestsEntered.Task.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    context.RequestAborted
                );
                return Read(context, accessor);
            })
            .RequireAuthorization();
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;

        IResult Read(HttpContext context, IActorContextAccessor accessor)
        {
            observations.EndpointCalls.AddOrUpdate(context.Request.Path.Value!, 1, (_, count) =>
                count + 1
            );
            return Results.Text(Snapshot(accessor));
        }

        IResult Fault(HttpContext context, IActorContextAccessor accessor)
        {
            _ = Read(context, accessor);
            throw new InvalidDataException("The first pass failed.");
        }

        IResult Absent(HttpContext context, IActorContextAccessor accessor)
        {
            _ = Read(context, accessor);
            return Results.NotFound();
        }
    }

    private static bool IsPublished(HttpContext context)
    {
        try
        {
            _ = context.RequestServices.GetRequiredService<IActorContextAccessor>().Current;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal static HttpRequestMessage Request(WebApplication app, string path, string subject)
    {
        var options = app
            .Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get("cookie");
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity(
                [new Claim("iss", "https://login.test"), new Claim("sub", subject)],
                "cookie"
            )
        );
        string ticket = options.TicketDataFormat.Protect(
            new AuthenticationTicket(principal, "cookie")
        );
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", options.Cookie.Name + "=" + ticket);
        return request;
    }

    internal static string Snapshot(IActorContextAccessor accessor)
    {
        ActorContext current = accessor.Current;
        return $"{current.Actor.Kind}:{current.Actor.Id?.Value ?? "none"}:{current.Initiator?.Id?.Value ?? "none"}";
    }
}

internal sealed class RequestObservations
{
    internal ConcurrentDictionary<string, int> MappingCalls { get; } = new();
    internal ConcurrentDictionary<string, int> EndpointCalls { get; } = new();
    internal ConcurrentQueue<(string? Subject, string Actor)> AuthorizationActors { get; } = new();
    internal Func<HttpContext, CancellationToken, ValueTask<ActorContext?>>? Resolve { get; init; }
    internal Action<HttpContext>? BeforeActor { get; init; }

    // Null until the host sees a failure, so an unobserved failure cannot pass as unpublished.
    internal bool? FailurePublished { get; set; }
    internal TaskCompletionSource ResolverEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<bool> CancellationObserved { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource BothRequestsEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int OverlappingRequests;
    internal int ResolverInstances;
    internal int NativeAuthentications;
    internal int NativeAuthorizations;
    internal string? BeforeReplacement { get; set; }
}

internal sealed class FixtureResolver(RequestObservations observations) : IHttpActorContextResolver
{
    // Counts constructions, so tests can show when the middleware resolves the resolver.
    internal int Instance { get; } = Interlocked.Increment(ref observations.ResolverInstances);

    public async ValueTask<ActorContext?> ResolveAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken
    )
    {
        observations.MappingCalls.AddOrUpdate(httpContext.Request.Path.Value!, 1, (_, count) =>
            count + 1
        );
        if (observations.Resolve is not null)
            return await observations.Resolve(httpContext, cancellationToken);

        if (httpContext.User.FindFirst("sub")?.Value == "deferred")
        {
            observations.ResolverEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        return httpContext.User.FindFirst("sub")?.Value switch
        {
            "external-alpha" => new ActorContext(Actor.Human(new ActorId("application-alpha"))),
            "external-beta" => new ActorContext(Actor.Human(new ActorId("application-beta"))),
            "workflow" => new ActorContext(
                Actor.System(new ActorId("maintenance")),
                Actor.Human(new ActorId("initiating-user"))
            ),
            "anonymous-output" => new ActorContext(Actor.Anonymous),
            _ => null,
        };
    }
}

internal sealed class ObserveActorRequirement : IAuthorizationRequirement;

internal sealed class ObserveActorHandler(
    IActorContextAccessor accessor,
    RequestObservations observations
) : AuthorizationHandler<ObserveActorRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        ObserveActorRequirement requirement
    )
    {
        observations.AuthorizationActors.Enqueue(
            (context.User.FindFirst("sub")?.Value, TestApplication.Snapshot(accessor))
        );
        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

internal sealed class ObservingPolicyEvaluator(
    IAuthorizationService authorization,
    RequestObservations observations
) : PolicyEvaluator(authorization)
{
    public override async Task<AuthenticateResult> AuthenticateAsync(
        AuthorizationPolicy policy,
        HttpContext context
    )
    {
        Interlocked.Increment(ref observations.NativeAuthentications);
        return await base.AuthenticateAsync(policy, context);
    }

    public override Task<PolicyAuthorizationResult> AuthorizeAsync(
        AuthorizationPolicy policy,
        AuthenticateResult authenticationResult,
        HttpContext context,
        object? resource
    )
    {
        Interlocked.Increment(ref observations.NativeAuthorizations);
        return base.AuthorizeAsync(policy, authenticationResult, context, resource);
    }
}
