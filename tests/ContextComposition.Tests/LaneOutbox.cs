using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.ContextCompositionTests;

// One outbox table from the package DDL under tenant row security, with the policies that
// TenantRls deploys and verifies for a model that names one exempt role. Also the exempt role, a
// lane login that inherits it and a runtime login that doesn't.
// Roles are cluster-wide, so every name is unique to the instance; disposal drops the database
// first, so the roles hold no privileges when they are dropped.
internal sealed class LaneOutbox : IAsyncDisposable
{
    internal const string Setting = "consumer.tenant_key";
    internal const string Alpha = "alpha";
    internal const string Beta = "beta";
    internal static readonly StorageTable Table = new("messaging", "outbox");
    internal static readonly Guid AlphaMessage = Guid.Parse("a0000000-0000-0000-0000-00000000000a");
    internal static readonly Guid BetaMessage = Guid.Parse("b0000000-0000-0000-0000-00000000000b");

    private readonly string _admin;

    private LaneOutbox(string admin, string role, string lane, string runtime)
    {
        _admin = admin;
        Role = role;
        Lane = lane;
        Runtime = runtime;
    }

    // The exempt role, an unquoted lowercase name as the lane verifier requires.
    internal string Role { get; }

    // Connection string of the lane login, a member of the exempt role with INHERIT.
    internal string Lane { get; }

    // Connection string of an ordinary login with the same data privileges and no membership.
    internal string Runtime { get; }
    internal string LaneLogin => Role + "_login";
    internal string RuntimeLogin => Role + "_runtime";

    internal static async Task<LaneOutbox> CreateAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    )
    {
        string admin = await postgres.CreateDatabaseAsync(token);
        string role = "cc_dispatch_lane_" + Guid.NewGuid().ToString("N");
        string lanePassword = Guid.NewGuid().ToString("N");
        string runtimePassword = Guid.NewGuid().ToString("N");
        var outbox = new LaneOutbox(
            admin,
            role,
            Login(admin, role + "_login", lanePassword),
            Login(admin, role + "_runtime", runtimePassword)
        );
        try
        {
            await outbox.ProvisionAsync(lanePassword, runtimePassword, token);
        }
        catch
        {
            await outbox.DisposeAsync();
            throw;
        }

        return outbox;
    }

    private static string Login(string admin, string user, string password) =>
        new NpgsqlConnectionStringBuilder(admin)
        {
            Username = user,
            Password = password,
        }.ConnectionString;

    private async Task ProvisionAsync(
        string lanePassword,
        string runtimePassword,
        CancellationToken token
    )
    {
        string table = $"\"{Table.Schema}\".\"{Table.Name}\"";
        await AdminSqlAsync(
            $"""
            DROP ROLE IF EXISTS "{RuntimeLogin}";
            DROP ROLE IF EXISTS "{LaneLogin}";
            DROP ROLE IF EXISTS "{Role}";
            CREATE ROLE "{Role}" NOLOGIN;
            CREATE ROLE "{LaneLogin}" LOGIN PASSWORD '{lanePassword}'
                NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE INHERIT;
            GRANT "{Role}" TO "{LaneLogin}";
            CREATE ROLE "{RuntimeLogin}" LOGIN PASSWORD '{runtimePassword}'
                NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE INHERIT;
            CREATE SCHEMA "{Table.Schema}";
            {PostgresMessagingSchema.CreateOutboxTableSql(Table)}
            GRANT USAGE ON SCHEMA "{Table.Schema}" TO "{Role}", "{RuntimeLogin}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON {table} TO "{Role}", "{RuntimeLogin}";
            """,
            token
        );

        await using var deployment = new LaneOutboxDatabase(
            new DbContextOptionsBuilder<LaneOutboxDatabase>()
                .UseNpgsql(_admin)
                .EnableServiceProviderCaching(false)
                .Options,
            Role
        );
        await TenantRls.ApplyAsync(deployment, token);
        await using var runtime = new NpgsqlConnection(Runtime);
        await runtime.OpenAsync(token);
        await TenantRls.VerifyAsync(deployment, runtime, token);
    }

    // The check that a host makes at deployment, on a connection of the lane's login.
    internal async Task VerifyLaneAsync(string login, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(token);
        await TenantRls.VerifyLaneAsync(connection, Role, token);
    }

    // One message for each tenant, enqueued through the package on an administrator transaction.
    internal async Task EnqueueBothTenantsAsync(CancellationToken token)
    {
        var outbox = new PostgresOutbox<DispatchLane>(Table);
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        using var payload = JsonDocument.Parse("""{"order":1}""");
        foreach (var (id, tenant) in new[] { (AlphaMessage, Alpha), (BetaMessage, Beta) })
            await outbox.EnqueueAsync(
                transaction,
                new OutgoingMessage(id, "orders", "order-placed", 1, payload.RootElement, tenant),
                token
            );

        await transaction.CommitAsync(token);
    }

    internal async Task<StoredRow[]> RowsAsync(CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT message_id, tenant_key, attempts, lease_token IS NOT NULL, dispatched_at IS NOT NULL
            FROM "{Table.Schema}"."{Table.Name}" ORDER BY message_id
            """,
            connection
        );
        var rows = new List<StoredRow>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add(
                new(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetBoolean(3),
                    reader.GetBoolean(4)
                )
            );

        return [.. rows];
    }

    // The rows the runtime login sees with the tenant setting, or without one when null.
    internal async Task<long> RuntimeCountAsync(string? tenant, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(Runtime);
        await connection.OpenAsync(token);
        await using (
            var select = new NpgsqlCommand(
                "SELECT pg_catalog.set_config(@setting, @tenant, false)",
                connection
            )
        )
        {
            select.Parameters.AddWithValue("setting", Setting);
            select.Parameters.AddWithValue("tenant", tenant ?? "");
            await select.ExecuteNonQueryAsync(token);
        }

        await using var count = new NpgsqlCommand(
            $"SELECT count(*) FROM \"{Table.Schema}\".\"{Table.Name}\"",
            connection
        );
        return (long)(await count.ExecuteScalarAsync(token))!;
    }

    internal async Task AdminSqlAsync(string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        var settings = new NpgsqlConnectionStringBuilder(_admin);
        string database = settings.Database!;
        settings.Database = "postgres";
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        foreach (
            string statement in (string[])
                [
                    $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)",
                    $"DROP ROLE IF EXISTS \"{RuntimeLogin}\"",
                    $"DROP ROLE IF EXISTS \"{LaneLogin}\"",
                    $"DROP ROLE IF EXISTS \"{Role}\"",
                ]
        )
        {
            await using var command = new NpgsqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
