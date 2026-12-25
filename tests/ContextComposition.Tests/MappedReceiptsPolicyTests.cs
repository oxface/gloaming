using Gloaming.CommandReceipts;
using Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;
using Gloaming.CommandReceipts.Postgres;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.ContextCompositionTests;

// A command receipts table that EF creates from the mapping takes its row security policy from the
// same model.
public sealed class MappedReceiptsPolicyTests(PostgreSqlFixture postgres)
{
    private static readonly CommandReceiptKey Alpha = new("alpha", "publish", Guid.NewGuid());
    private static readonly CommandReceiptKey Beta = new("beta", "publish", Guid.NewGuid());

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MappedReceipts_WithAPolicyFromTheirModel_PassVerificationAndHideOtherTenants()
    {
        string admin = await postgres.CreateDatabaseAsync(Token);
        string login = "mapped_receipts_" + Guid.NewGuid().ToString("N");
        string runtime = new NpgsqlConnectionStringBuilder(admin)
        {
            Username = login,
            Password = login,
        }.ConnectionString;
        await using var owner = MappedReceiptsDatabase.Create(admin);
        await owner.Database.ExecuteSqlRawAsync(owner.Database.GenerateCreateScript(), Token);
        await using (var connection = new NpgsqlConnection(admin))
        {
            await connection.OpenAsync(Token);
            await using var roles = new NpgsqlCommand(
                $"""
                CREATE ROLE {login} LOGIN PASSWORD '{login}' NOSUPERUSER NOBYPASSRLS;
                GRANT USAGE ON SCHEMA orders TO {login};
                GRANT SELECT, INSERT ON orders.command_receipts TO {login};
                """,
                connection
            );
            await roles.ExecuteNonQueryAsync(Token);
        }

        await using (var transaction = await owner.Database.BeginTransactionAsync(Token))
        {
            foreach (var key in new[] { Alpha, Beta })
                await MappedReceiptsDatabase.Receipts.RetainAsync(
                    transaction.GetDbTransaction(),
                    key,
                    "input",
                    new(1, key.ScopeKey),
                    Token
                );
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(["alpha", "beta"], await ReplayedAsAlphaAsync(runtime));

        await TenantRowSecurityInventory.ApplyAsync(owner, Token);

        await TenantRowSecurityInventory.VerifyAsync(owner, runtime, Token);
        Assert.Equal(["alpha", null], await ReplayedAsAlphaAsync(runtime));
    }

    // What the store finds for each tenant's key on a transaction of the tenant alpha.
    private static async Task<string?[]> ReplayedAsAlphaAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using var tenant = new NpgsqlCommand(
            "SET LOCAL app.tenant_id = 'alpha'",
            connection,
            transaction
        );
        await tenant.ExecuteNonQueryAsync(Token);

        var receipts = MappedReceiptsDatabase.Receipts;
        return
        [
            (await receipts.AcquireAsync(transaction, Alpha, "input", Token))?.Payload,
            (await receipts.AcquireAsync(transaction, Beta, "input", Token))?.Payload,
        ];
    }
}

internal sealed class MappedReceiptsDatabase(DbContextOptions<MappedReceiptsDatabase> options)
    : DbContext(options)
{
    internal static PostgresCommandReceipts Receipts { get; } = new("orders");

    internal static MappedReceiptsDatabase Create(string connection) =>
        new(new DbContextOptionsBuilder<MappedReceiptsDatabase>().UseNpgsql(connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting("app.tenant_id");
        modelBuilder.ConfigurePostgresCommandReceiptTable("orders");
        modelBuilder
            .Entity("Gloaming.CommandReceipt:orders.command_receipts")
            .WithRlsPolicy("ScopeKey");
    }
}
