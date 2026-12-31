using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.Tests;

internal static class ContextFormExtensions
{
    internal static IServiceCollection AddContext<TContext>(
        this IServiceCollection services,
        ContextForm form
    )
        where TContext : DbContext =>
        form switch
        {
            ContextForm.Context => services.AddDbContext<TContext>(Configure),
            ContextForm.Factory => services.AddDbContextFactory<TContext>(Configure),
            ContextForm.PooledContext => services.AddDbContextPool<TContext>(Configure),
            ContextForm.PooledFactory => services.AddPooledDbContextFactory<TContext>(Configure),
            _ => throw new ArgumentOutOfRangeException(nameof(form)),
        };

    internal static TContext CreateContext<TContext>(
        this IServiceProvider provider,
        ContextForm form
    )
        where TContext : DbContext =>
        form is ContextForm.Context or ContextForm.PooledContext
            ? provider.GetRequiredService<TContext>()
            : provider.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContext();

    private static void Configure(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=unused;Database=unused;Username=unused");
}
