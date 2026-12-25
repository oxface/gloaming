using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.ContextCompositionTests;

// An outbox table that EF creates from the mapping takes its row security policy from the same
// model.
public sealed class MappedOutboxPolicyTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MappedOutbox_WithAPolicyFromItsModel_PassesVerificationAndHidesOtherTenants()
    {
        string admin = await postgres.CreateDatabaseAsync(Token);
        string login = "mapped_outbox_" + Guid.NewGuid().ToString("N");
        string runtime = new NpgsqlConnectionStringBuilder(admin)
        {
            Username = login,
            Password = login,
        }.ConnectionString;
        await using var owner = MappedOutboxDatabase.Create(admin);
        await owner.Database.ExecuteSqlRawAsync(owner.Database.GenerateCreateScript(), Token);
        await ExecuteAsync(
            admin,
            $"""
            CREATE ROLE {login} LOGIN PASSWORD '{login}' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA messaging TO {login};
            GRANT SELECT, INSERT, UPDATE ON messaging.outbox TO {login};
            """
        );
        await EnqueueAsync(owner, "alpha");
        await EnqueueAsync(owner, "beta");
        Assert.Equal(2L, await ExecuteAsync(runtime, MappedOutboxDatabase.CountAsAlpha));

        await TenantRowSecurityInventory.ApplyAsync(owner, Token);

        await TenantRowSecurityInventory.VerifyAsync(owner, runtime, Token);
        Assert.Equal(1L, await ExecuteAsync(runtime, MappedOutboxDatabase.CountAsAlpha));
    }

    private static async Task EnqueueAsync(MappedOutboxDatabase database, string tenant)
    {
        using var payload = JsonDocument.Parse("{}");
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresOutbox<MappedOutboxDatabase>(MappedOutboxDatabase.Outbox).EnqueueAsync(
            transaction.GetDbTransaction(),
            new(Guid.NewGuid(), "orders", "order-placed", 1, payload.RootElement, tenant),
            Token
        );
        await transaction.CommitAsync(Token);
    }

    private static async Task<object?> ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Token);
    }
}

internal sealed class MappedOutboxDatabase(DbContextOptions<MappedOutboxDatabase> options)
    : DbContext(options)
{
    internal const string CountAsAlpha =
        "SET app.tenant_id = 'alpha'; SELECT count(*) FROM messaging.outbox";

    internal static StorageTable Outbox { get; } = new("messaging", "outbox");

    internal static MappedOutboxDatabase Create(string connection) =>
        new(new DbContextOptionsBuilder<MappedOutboxDatabase>().UseNpgsql(connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting("app.tenant_id");
        modelBuilder.ConfigurePostgresOutboxTable(Outbox);
        modelBuilder.Entity("Gloaming.Outbox:messaging.outbox").WithRlsPolicy("TenantKey");
    }
}
