using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

// The proof database plus the lane's role and login. The role has one name for the whole test
// process, so every class that uses this proof is in its collection, whose tests run one at a time.
internal sealed class LaneProof : IAsyncDisposable
{
    private LaneProof(ProofDatabase database, string lane)
    {
        Database = database;
        Lane = lane;
    }

    internal ProofDatabase Database { get; }

    // Connection string of the lane login, a member of the exempt role with INHERIT.
    internal string Lane { get; }
    internal string LaneLogin => new NpgsqlConnectionStringBuilder(Lane).Username!;
    internal string Runtime => Database.Runtime;
    internal string Role => Database.Role;

    internal static async Task<LaneProof> CreateAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    )
    {
        var database = await ProofDatabase.CreateAsync(
            postgres,
            ProvisionAsync,
            "workspace.accounts",
            token
        );
        string login = database.Role + "_lane";
        string password = Guid.NewGuid().ToString("N");
        try
        {
            await database.AdminSqlAsync(
                $"""
                CREATE ROLE "{login}" LOGIN PASSWORD '{password}'
                    NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE INHERIT;
                GRANT {AccountsDatabase.LaneRole} TO "{login}";
                """,
                token
            );
        }
        catch
        {
            await DropAsync(database, []);
            throw;
        }

        return new(
            database,
            new NpgsqlConnectionStringBuilder(database.Runtime)
            {
                Username = login,
                Password = password,
            }.ConnectionString
        );
    }

    // Provisioning lane: the admin creates the exempt role, table and policies and grants the
    // lane role only data privileges.
    private static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
    {
        await proof.AdminSqlAsync(
            $"""
            DROP ROLE IF EXISTS {AccountsDatabase.LaneRole};
            CREATE ROLE {AccountsDatabase.LaneRole} NOLOGIN;
            """,
            token
        );
        await using var database = new AccountsDatabase(
            new DbContextOptionsBuilder<AccountsDatabase>().UseNpgsql(proof.Admin).Options,
            new TenantContextAccessor()
        );
        await database.Database.EnsureCreatedAsync(token);

        await proof.AdminSqlAsync(
            $"""
            INSERT INTO workspace.accounts (id, tenant_id, name) VALUES
                ('{AccountsDatabase.AlphaAccount}', '{AccountsDatabase.Alpha}', 'Alpha'),
                ('{AccountsDatabase.BetaAccount}', '{AccountsDatabase.Beta}', 'Beta');
            GRANT USAGE ON SCHEMA workspace TO {AccountsDatabase.LaneRole};
            GRANT SELECT, INSERT, UPDATE, DELETE ON workspace.accounts
                TO {AccountsDatabase.LaneRole};
            """,
            token
        );
        await TenantRls.ApplyAsync(database, token);
    }

    // Verifies the login on a connection of its own.
    internal static async Task VerifyLaneAsync(
        string lane,
        string exemptRole,
        CancellationToken token
    )
    {
        await using var connection = new NpgsqlConnection(lane);
        await connection.OpenAsync(token);
        await TenantRls.VerifyLaneAsync(connection, exemptRole, token);
    }

    internal async Task<string> AdminNamesAsync(CancellationToken token) =>
        await Database.AdminScalarAsync<string>(
            "SELECT string_agg(name, ',' ORDER BY name) FROM workspace.accounts",
            token
        );

    public async ValueTask DisposeAsync()
    {
        await using (var lane = new NpgsqlConnection(Lane))
            NpgsqlConnection.ClearPool(lane);

        await DropAsync(Database, [LaneLogin]);
    }

    // The database goes first, so the roles hold no privileges when they are dropped.
    private static async Task DropAsync(ProofDatabase database, string[] logins)
    {
        var settings = new NpgsqlConnectionStringBuilder(database.Admin) { Database = "postgres" };
        await database.DisposeAsync();
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        using var identifiers = new NpgsqlCommandBuilder();
        foreach (string role in (string[])[.. logins, AccountsDatabase.LaneRole])
        {
            await using var drop = new NpgsqlCommand(
                $"DROP ROLE IF EXISTS {identifiers.QuoteIdentifier(role)}",
                connection
            );
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
