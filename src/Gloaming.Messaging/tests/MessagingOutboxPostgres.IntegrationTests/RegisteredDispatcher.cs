using Gloaming.Messaging.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// Proofs that dispatch on a particular context and publisher instance resolve the dispatcher that
// AddPostgresOutboxDispatcher registers for the proofs' outbox table.
internal static class RegisteredDispatcher
{
    internal static ContextDispatcher<TContext> Create<TContext, TPublisher>(
        TContext database,
        TPublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TContext>? failurePolicy = null,
        ILogger? logger = null
    )
        where TContext : DbContext
        where TPublisher : class, IMessagePublisher
    {
        var services = new ServiceCollection().AddSingleton(database).AddSingleton(publisher);
        if (failurePolicy is not null)
            services.AddSingleton(failurePolicy);
        services
            .AddSingleton<ILoggerFactory>(new SingleLoggerFactory(logger ?? NullLogger.Instance))
            .AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddPostgresOutboxDispatcher<TContext, TPublisher>(OutboxProof.Table, options);
        using var provider = services.BuildServiceProvider();
        return new(database, provider.GetRequiredService<IOutboxDispatcher<TContext>>());
    }

    private sealed class SingleLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }
}
