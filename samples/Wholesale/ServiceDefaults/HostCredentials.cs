using Microsoft.Extensions.Configuration;

namespace Gloaming.Samples.Wholesale.ServiceDefaults;

// One guard for every Wholesale host that runs on a restricted login: it holds only the
// connection strings it names, and never the database administrator's password. Finite setup
// commands hold the provisioning credential instead and do not call this.
public static class HostCredentials
{
    public static void RequireOnly(
        IConfiguration configuration,
        string host,
        params string[] connections
    )
    {
        ArgumentNullException.ThrowIfNull(configuration);

        bool foreign =
            configuration
                .GetSection("ConnectionStrings")
                .GetChildren()
                .Any(entry =>
                    !string.IsNullOrEmpty(entry.Value)
                    && !connections.Contains(entry.Key, StringComparer.OrdinalIgnoreCase)
                ) || !string.IsNullOrEmpty(configuration["Parameters:postgres-password"]);
        if (foreign)
            throw new InvalidOperationException(
                $"Keep credentials other than {string.Join(", ", connections.Select(name => "ConnectionStrings:" + name))} out of the {host} host."
            );
    }
}
