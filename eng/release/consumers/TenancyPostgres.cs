using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

string connection = Environment.GetEnvironmentVariable("GLOAMING_PACKAGE_TEST_CONNECTION_STRING")
    ?? throw new InvalidOperationException("A disposable PostgreSQL connection is required.");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = deadline.Token;
using var tenancy = new TenantContextAccessor();
const string key = "package-proof-tenant";
const string setting = "package_proof.tenant";
tenancy.Initialize(TenantContext.ForTenant(new(key)));
await using var database = new DbContext(
    new DbContextOptionsBuilder().UseNpgsql(connection).Options
);
await database.Database.OpenConnectionAsync(token);
await using (var transaction = await database.Database.BeginTransactionAsync(token))
{
    await database.EstablishTenantDatabaseContextAsync(tenancy, setting, token);
    if (await ReadSettingAsync() != key || database.Database.CurrentTransaction != transaction)
        throw new InvalidOperationException("The tenant must be set in the caller's transaction.");

    await transaction.CommitAsync(token);
}

if (!string.IsNullOrEmpty(await ReadSettingAsync()))
    throw new InvalidOperationException("The connection retained the transaction's tenant.");

Console.WriteLine("PASS transaction-local tenant context from the installed package");

Task<string> ReadSettingAsync() =>
    database
        .Database.SqlQueryRaw<string>(
            "SELECT current_setting('package_proof.tenant', true) AS \"Value\""
        )
        .SingleAsync(token);
