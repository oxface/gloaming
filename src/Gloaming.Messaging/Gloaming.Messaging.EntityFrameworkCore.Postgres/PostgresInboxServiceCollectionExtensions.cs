using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

/// <summary>Independent intake and local processing registration for an explicit module context.</summary>
public static class PostgresInboxServiceCollectionExtensions
{
    /// <summary>Registers bounded dead-letter inspection and conditional retry. Authorize each invocation in consumer code.</summary>
    public static IServiceCollection AddPostgresInboxDeadLetters<TDbContext>(
        this IServiceCollection services
    )
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<
            IInboxDeadLetters<TDbContext>,
            PostgresInboxDeadLetters<TDbContext>
        >();
        return services;
    }

    /// <summary>Registers scoped retained intake. Requires no handler, outbox, publisher or worker.</summary>
    public static IServiceCollection AddPostgresInbox<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IInbox<TDbContext>, PostgresInbox<TDbContext>>();
        return services;
    }

    /// <summary>Registers scoped processing; the caller passes each step its subscription's handler.</summary>
    /// <remarks>
    /// Each step runs in the caller's ReadCommitted transaction. Does not start a worker or create tables.
    /// A container holds one processor per context: a second registration for the same context
    /// throws rather than dropping its options.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A processor is already registered for <typeparamref name="TDbContext"/>.</exception>
    public static IServiceCollection AddPostgresInboxProcessor<TDbContext>(
        this IServiceCollection services,
        InboxProcessingOptions options
    )
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        if (!FailureAccounting.AdmitsRetryDelay(options.RetryDelay))
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Use a nonnegative inbox retry delay."
            );
        if (
            services.Any(item =>
                item.ServiceType == typeof(IInboxProcessor<TDbContext>) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                "An inbox processor is already registered for this context."
            );

        services.AddScoped<IInboxProcessor<TDbContext>>(
            provider => new PostgresInboxProcessor<TDbContext>(
                provider.GetRequiredService<TDbContext>(),
                provider,
                options,
                provider.GetService<ILogger<PostgresInboxProcessor<TDbContext>>>()
            )
        );
        return services;
    }
}
