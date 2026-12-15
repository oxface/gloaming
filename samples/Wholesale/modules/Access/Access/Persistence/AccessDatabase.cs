using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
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
        services.AddAuditValidation<AccessDbContext>();
        return services.AddDbContext<AccessDbContext>(
            (provider, options) =>
            {
                Configure(options, connection);
                options.ConfigureGloamingCapabilities<AccessDbContext>(provider);
            }
        );
    }

    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options.UseNpgsql(connectionString, postgres =>
            postgres.MigrationsHistoryTable("__EFMigrationsHistory", "access")
        );
}
