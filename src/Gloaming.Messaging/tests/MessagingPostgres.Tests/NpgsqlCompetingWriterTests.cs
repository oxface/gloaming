using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Competing writers through plain Npgsql, the way NpgsqlStorageTests runs one session at a time.
public sealed class NpgsqlCompetingWriterTests(PostgreSqlFixture postgres)
    : CompetingWriterBehaviour<NpgsqlStorageTests.Billing>
{
    protected override async Task<
        ServerStorageHarness<NpgsqlStorageTests.Billing>
    > HarnessAsync() => await NpgsqlHarness<NpgsqlStorageTests.Billing>.CreateAsync(postgres);
}
