using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The scheduling behaviour suite on PostgreSQL through plain Npgsql, as a consumer without EF calls
// it.
public sealed class NpgsqlSchedulingTests(PostgreSqlFixture postgres)
    : CompetingSchedulingBehaviour<NpgsqlSchedulingTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected override async Task<ServerSchedulingHarness<Billing>> ServerHarnessAsync()
    {
        var (connection, reads) = await NpgsqlHarness<Billing>.CreateDatabaseAsync(
            postgres,
            PostgresScheduling.Ddl
        );
        return new PostgresScheduling.Harness<Billing>(
            new NpgsqlHarness<Billing>(connection, reads)
        );
    }
}
