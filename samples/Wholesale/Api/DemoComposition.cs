using Gloaming.ActorIdentity;
using Gloaming.ActorIdentity.AspNetCore;
using Gloaming.Samples.Wholesale.Access;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Api.HttpIntegration;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Api;

public static class DemoComposition
{
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        NativeAuthentication.Configure(services, configuration);
        // By default the framework keeps keys in the user's profile and isolates them by the
        // application's path. A container loses the first and replicas can differ in the second.
        var dataProtection = services
            .AddDataProtection()
            .SetApplicationName("Gloaming.Samples.Wholesale.Api");
        if (configuration["DataProtection:KeysDirectory"] is { Length: > 0 } keys)
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keys));

        services.AddAuthorization(options =>
        {
            var authenticated = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
            options.DefaultPolicy = authenticated;
            options.FallbackPolicy = authenticated;
        });
        string connection = configuration.GetConnectionString("Access") is { Length: > 0 } access
            ? access
            : throw new InvalidOperationException(
                "Configure ConnectionStrings:Access with the restricted Access login."
            );
        string sales = configuration.GetConnectionString("Sales") is { Length: > 0 } configured
            ? configured
            : throw new InvalidOperationException(
                "Configure ConnectionStrings:Sales with the restricted Sales login."
            );
        services.AddAccessDatabase(connection);
        services.AddAccessQueries();
        services.AddMembershipAdministration();
        services.AddHttpActorContext<ApplicationActorResolver>();
        services.AddInventoryDatabase(connection);
        services.AddInventoryQueries();
        services.AddSalesHttpDatabase(sales);
        services.AddCustomerProfiles();
        services.AddDraftOrderQueries();
        services.AddDraftOrderCommands();
        services.AddScoped<IAuthorizationHandler, DraftOrderAuthorizationHandler>();
        services.AddScoped<DraftOrderEdits>();
        services.AddScoped<SalesReadTransaction>();
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-TOKEN";
            options.Cookie.Name = "wholesale.csrf";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
        });
        services.AddSingleton<IAntiforgeryAdditionalDataProvider, ActorAntiforgeryData>();
        services
            .AddHealthChecks()
            .AddCheck<WholesaleDatabaseHealthCheck>(
                "wholesale-database",
                timeout: TimeSpan.FromSeconds(5)
            );
        services.AddProblemDetails();
        services.AddExceptionHandler<ContextExceptionHandler>();
    }

    public static void ConfigureHttp(WebApplication app)
    {
        app.UseExceptionHandler();
        // Redirects once an HTTPS port is known, from HTTPS_PORT or the server's own addresses.
        app.UseHttpsRedirection();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseHttpActorContext();
        app.UseHttpTenantContext();
        app.MapGet("/health", () => TypedResults.Ok("healthy")).AllowAnonymous().AllowTenantless();
        app.MapGet("/antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(
                    new AntiforgeryResponse(antiforgery.GetAndStoreTokens(context).RequestToken!)
                );
            })
            .RequireAuthorization()
            .AllowTenantless();
        app.MapGet("/identity", ReadIdentity).RequireAuthorization().AllowTenantless();
        app.MapGet("/login", () =>
                TypedResults.Challenge(
                    new AuthenticationProperties { RedirectUri = "/identity" },
                    [NativeAuthentication.OidcScheme]
                )
            )
            .AllowAnonymous()
            .AllowTenantless();
        // Ends the cookie session, then the provider's at its discovered end-session endpoint.
        app.MapPost("/logout", () =>
                TypedResults.SignOut(
                    new AuthenticationProperties { RedirectUri = "/health" },
                    [
                        CookieAuthenticationDefaults.AuthenticationScheme,
                        NativeAuthentication.OidcScheme,
                    ]
                )
            )
            .RequireAuthorization()
            .AllowTenantless()
            // A redirect to /login would sign an anonymous caller back in at the provider.
            .DisableCookieRedirect()
            .AddEndpointFilter<ValidateAntiforgeryFilter>();
    }

    public static void MapOrganizationEndpoints(
        IEndpointRouteBuilder endpoints,
        string catalogPattern,
        string identityPattern,
        string stockPattern
    ) => OrganizationEndpoints.Map(endpoints, catalogPattern, identityPattern, stockPattern);

    private static Ok<IdentityResponse> ReadIdentity(IActorContextAccessor accessor)
    {
        Actor actor = accessor.Current.Actor;
        return TypedResults.Ok(new IdentityResponse(actor.Kind, actor.Id?.Value));
    }
}

public sealed record AntiforgeryResponse(string RequestToken);
