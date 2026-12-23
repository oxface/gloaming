using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Samples.Messaging.Dapper;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Competing writers through the Dapper sample's own code, the way DapperSampleTests runs one session
// at a time.
public sealed class DapperSampleCompetingWriterTests(PostgreSqlFixture postgres)
    : CompetingWriterBehaviour<DapperModule>
{
    protected override async Task<ServerStorageHarness<DapperModule>> HarnessAsync() =>
        await DapperSampleHarness.CreateAsync(postgres);
}
