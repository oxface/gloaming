using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

public sealed class NpgsqlCancellationTests(PostgreSqlFixture postgres)
    : ServerCancellationBehaviour<NpgsqlStorageTests.Billing>
{
    protected override async Task<
        ServerStorageHarness<NpgsqlStorageTests.Billing>
    > ServerHarnessAsync() => await NpgsqlHarness<NpgsqlStorageTests.Billing>.CreateAsync(postgres);

    protected override string LockTableSql(string table) =>
        $"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE";
}
