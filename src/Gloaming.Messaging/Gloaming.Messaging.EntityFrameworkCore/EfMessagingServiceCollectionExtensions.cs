using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Registration of the EF connection and transaction sources of a context-backed store.</summary>
public static class EfMessagingServiceCollectionExtensions
{
    /// <summary>Registers <see cref="EfOutboxConnectionSource{TContext}"/> as the context's scoped outbox connection source.</summary>
    /// <remarks>
    /// A second call for the same context changes nothing. An outbox connection source registered
    /// earlier for the context stays, and the EF source is not added. Registers no context,
    /// dispatcher or worker.
    /// </remarks>
    /// <typeparam name="TContext">The scoped context, which is also the store key.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddEfOutboxConnectionSource<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<
            IOutboxConnectionSource<TContext>,
            EfOutboxConnectionSource<TContext>
        >();
        return services;
    }

    /// <summary>Registers <see cref="EfInboxTransactionSource{TContext}"/> as the context's scoped inbox transaction source.</summary>
    /// <remarks>
    /// A second call for the same context changes nothing. An inbox transaction source registered
    /// earlier for the context stays, and the EF source is not added. Registers no context,
    /// processor, handler or worker.
    /// </remarks>
    /// <typeparam name="TContext">The scoped context, which is also the store key.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddEfInboxTransactionSource<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<
            IInboxTransactionSource<TContext>,
            EfInboxTransactionSource<TContext>
        >();
        return services;
    }
}
