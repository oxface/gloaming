using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Samples.Messaging.Dapper;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The storage behaviour suite run through the Dapper sample's own code (DapperSampleHarness). The
// suite's caller opens the connections and begins, commits or rolls back the transactions, as the
// sample's caller would. DapperSampleCompetingWriterTests runs the rest of the suite this way.
public sealed class DapperSampleTests(PostgreSqlFixture postgres)
    : ServerStorageBehaviour<DapperModule>
{
    [Fact]
    public void DapperSample_ByItsAssemblyReferences_UsesDapperAndNoEntityFrameworkCore()
    {
        string[] references = typeof(InvoiceIssuer)
            .Assembly.GetReferencedAssemblies()
            .Select(name => name.Name!)
            .ToArray();

        Assert.Contains("Dapper", references);
        Assert.DoesNotContain(references, name =>
            name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
        );
    }

    protected override async Task<StorageHarness<DapperModule>> HarnessAsync() =>
        await DapperSampleHarness.CreateAsync(postgres);
}
