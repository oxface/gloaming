using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// One statement on a connection of its own, outside the code under test.
internal static class Sql
{
    internal static async Task ExecuteAsync(
        string connectionString,
        string sql,
        CancellationToken token,
        params NpgsqlParameter[] parameters
    )
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(token);
    }

    internal static async Task<T> ScalarAsync<T>(
        string connectionString,
        string sql,
        CancellationToken token,
        params NpgsqlParameter[] parameters
    )
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return (T)(await command.ExecuteScalarAsync(token))!;
    }

    internal static Task<long> CountAsync(
        string connectionString,
        string sql,
        CancellationToken token,
        params NpgsqlParameter[] parameters
    ) => ScalarAsync<long>(connectionString, sql, token, parameters);
}
