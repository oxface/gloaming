using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// PostgreSQL role names are server-wide, so every proof names its restricted logins afresh.
internal static class TestLogins
{
    internal static string New(string owner, string prefix) =>
        new NpgsqlConnectionStringBuilder(owner)
        {
            Username = prefix + Guid.NewGuid().ToString("N"),
            Password = Guid.NewGuid().ToString("N"),
        }.ConnectionString;
}
