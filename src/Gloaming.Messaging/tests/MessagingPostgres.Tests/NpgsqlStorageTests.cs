using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The storage behaviour suite on PostgreSQL through plain Npgsql, as a consumer without EF calls
// it: the caller opens each connection, begins and ends each transaction and creates the tables
// from the package's DDL. Nothing is registered and no DbContext exists.
// NpgsqlCompetingWriterTests runs the rest of the suite this way, and the DapperSample classes run
// the same suite through the Dapper sample's own code.
public sealed class NpgsqlStorageTests(PostgreSqlFixture postgres)
    : ServerStorageBehaviour<NpgsqlStorageTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    [Fact]
    public void PostgresStorageAndItsPlainConsumer_ByAssemblyReferences_UseNoEntityFrameworkCore()
    {
        static bool IsEf(System.Reflection.AssemblyName name) =>
            name.Name!.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal);

        Assert.DoesNotContain(typeof(PostgresOutbox<>).Assembly.GetReferencedAssemblies(), name =>
            IsEf(name)
        );
        Assert.DoesNotContain(typeof(NpgsqlStorageTests).Assembly.GetReferencedAssemblies(), name =>
            IsEf(name)
        );
    }

    protected override async Task<StorageHarness<Billing>> HarnessAsync() =>
        await NpgsqlHarness<Billing>.CreateAsync(postgres);
}
