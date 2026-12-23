using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The recurrence behaviour suite on PostgreSQL through plain Npgsql, as a consumer without EF calls
// it.
public sealed class NpgsqlRecurrenceTests(PostgreSqlFixture postgres)
    : RecurrenceBehaviour<NpgsqlRecurrenceTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected override async Task<RecurrenceHarness<Billing>> HarnessAsync()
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
