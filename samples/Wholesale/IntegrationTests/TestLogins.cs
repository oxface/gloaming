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

    internal static string Name(string connection) =>
        new NpgsqlConnectionStringBuilder(connection).Username!;

    // Samples the other client sessions in the observer's database for two seconds. The proofs'
    // connections are unpooled, so a running worker shows up while it polls.
    internal static async Task<string[]> ObservedAsync(string observer, CancellationToken token)
    {
        var logins = new SortedSet<string>(StringComparer.Ordinal);
        await using var connection = new NpgsqlConnection(observer);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            """
            SELECT DISTINCT usename FROM pg_stat_activity
            WHERE datname = current_database() AND pid <> pg_backend_pid()
                AND backend_type = 'client backend' AND usename IS NOT NULL
            """,
            connection
        );
        var until = DateTimeOffset.UtcNow.AddSeconds(2);
        while (DateTimeOffset.UtcNow < until)
        {
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                    logins.Add(reader.GetString(0));

            await Task.Delay(10, token);
        }

        return [.. logins];
    }
}
