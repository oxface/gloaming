using Gloaming.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Access.Persistence;

public static class AccessDatabase
{
    public static IServiceCollection AddAccessDatabase(
        this IServiceCollection services,
        string connection
    )
    {
        services.AddDbContext<AccessDbContext>(options => Configure(options, connection));
        return services.AddAuditSaveGuard<AccessDbContext>();
    }

    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options.UseNpgsql(connectionString, postgres =>
            postgres.MigrationsHistoryTable("__EFMigrationsHistory", "access")
        );
}
