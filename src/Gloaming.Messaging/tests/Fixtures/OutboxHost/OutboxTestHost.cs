using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Samples.Messaging.Exports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Samples.Messaging.Tests.Fixtures.Outbox;

public static class OutboxTestHost
{
    public static WebApplication Build(
        string connection,
        string url,
        Uri? receiver = null,
        bool worker = false,
        string? operatorToken = null,
        TimeSpan? leaseDuration = null
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { ApplicationName = typeof(OutboxTestHost).Assembly.FullName }
        );
        builder.WebHost.UseUrls(url);
        builder.Services.AddDbContext<ExportDbContext>(options =>
            ExportDbContext.Configure(options, connection)
        );
        builder.Services.Configure<HostOptions>(options =>
            options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost
        );
        builder.Services.AddHealthChecks();
        if (worker)
        {
            ArgumentNullException.ThrowIfNull(receiver);

            builder.Services.AddSingleton(_ => new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(10),
            });
            builder.Services.AddScoped(provider => new HttpCommandPublisher(
                provider.GetRequiredService<HttpClient>(),
                receiver
            ));
            builder.Services.AddPostgresOutboxDispatcher<ExportDbContext, HttpCommandPublisher>(
                ExportDbContext.Outbox,
                new(leaseDuration ?? TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5))
            );
            builder.Services.AddOutboxFailurePolicy<ExportDbContext, ExportOutboxFailurePolicy>();
            builder.Services.AddOutboxWorker<ExportDbContext>(
                new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)),
                EfMessaging.OpenDispatchConnectionAsync<ExportDbContext>
            );
        }

        if (operatorToken is not null)
        {
            builder.Services.AddSingleton(new ExportOperatorCredential(operatorToken));
            builder
                .Services.AddAuthentication(ExportOperatorAuthenticationHandler.SchemeName)
                .AddScheme<
                    Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions,
                    ExportOperatorAuthenticationHandler
                >(ExportOperatorAuthenticationHandler.SchemeName, _ => { });
            builder.Services.AddAuthorization(options =>
                options.AddPolicy(ExportOperatorAuthenticationHandler.Permission, policy =>
                    policy
                        .AddAuthenticationSchemes(ExportOperatorAuthenticationHandler.SchemeName)
                        .RequireAuthenticatedUser()
                        .RequireClaim("permission", ExportOperatorAuthenticationHandler.Permission)
                )
            );
            builder.Services.AddPostgresOutboxDeadLetters<ExportDbContext>(ExportDbContext.Outbox);
        }

        var app = builder.Build();
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false })
            .AllowAnonymous();
        if (operatorToken is not null)
            ExportOutboxOperations.Map(app);

        return app;
    }
}
