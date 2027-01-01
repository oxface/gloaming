using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Registers the staging of audit entries and the audit save guard.</summary>
public static class AuditServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="EfAudit{TContext}"/> as the scoped <see cref="IAudit{TContext}"/> of one
    /// context, together with the audit save guard.
    /// </summary>
    /// <remarks>
    /// Call it after <c>AddDbContext</c>, as <see cref="AddAuditSaveGuard{TContext}"/>, which it
    /// includes. An entry's details can have the default size that <see cref="EfAudit{TContext}"/>
    /// admits. An <see cref="IAudit{TContext}"/> that is already registered stays as it is, so a second
    /// call changes nothing.
    /// </remarks>
    /// <typeparam name="TContext">The context that stages and saves audit entries.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddAudit<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IAudit<TContext>, EfAudit<TContext>>();
        return services.AddAuditSaveGuard<TContext>();
    }

    /// <summary>
    /// Registers <see cref="EfAudit{TContext}"/> with a size limit for details as the scoped
    /// <see cref="IAudit{TContext}"/> of one context, together with the audit save guard.
    /// </summary>
    /// <remarks>
    /// Call it once for each context, after <c>AddDbContext</c>, as
    /// <see cref="AddAuditSaveGuard{TContext}"/>, which it includes.
    /// </remarks>
    /// <typeparam name="TContext">The context that stages and saves audit entries.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <param name="maxDetailsBytes">The most UTF-8 bytes of JSON text an entry's details can
    /// have; staging refuses larger details.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDetailsBytes"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">An <see cref="IAudit{TContext}"/> is already
    /// registered.</exception>
    public static IServiceCollection AddAudit<TContext>(
        this IServiceCollection services,
        int maxDetailsBytes
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDetailsBytes);
        // Keeping the first registration would drop this limit without a word.
        if (
            services.Any(item =>
                item.ServiceType == typeof(IAudit<TContext>) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                $"{typeof(IAudit<TContext>)} is already registered; register it once."
            );

        services.AddScoped<IAudit<TContext>>(provider => new EfAudit<TContext>(
            provider.GetRequiredService<TContext>(),
            maxDetailsBytes
        ));
        return services.AddAuditSaveGuard<TContext>();
    }

    /// <summary>
    /// Registers the audit save guard for one context and installs the save coordinator that runs
    /// it.
    /// </summary>
    /// <remarks><see cref="AddAudit{TContext}(IServiceCollection)"/> includes it. Call it alone where
    /// the application registers or constructs its <see cref="IAudit{TContext}"/> itself.</remarks>
    /// <typeparam name="TContext">The context that stages and saves audit entries.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddAuditSaveGuard<TContext>(this IServiceCollection services)
        where TContext : DbContext => services.AddSaveCapability<TContext, AuditGuard<TContext>>();
}
