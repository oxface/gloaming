using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Samples.Messaging.Dapper;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The storage behaviour suite run through the Dapper sample: its migration creates the tables,
// its InvoiceIssuer writes each invoice and message, and its OrderPlacedHandler writes each
// consumed order's invoice. The suite's caller opens the connections and begins, commits or
// rolls back the transactions, as the sample's caller would.
public sealed class DapperSampleTests(PostgreSqlFixture postgres) : StorageBehaviour<DapperModule>
{
    [Fact]
    public void TheSampleUsesDapperAndNoEntityFrameworkCore()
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

    protected override async Task<StorageHarness<DapperModule>> HarnessAsync()
    {
        var (connection, reads) = await NpgsqlHarness<DapperModule>.CreateDatabaseAsync(
            postgres,
            [BillingMigration.Sql]
        );
        return new Harness(connection, reads);
    }

    private sealed class Harness(string connection, Npgsql.NpgsqlConnection reads)
        : NpgsqlHarness<DapperModule>(connection, reads)
    {
        // The sample's stores are bound to its own table identities, which name the tables the
        // suite reads.
        private readonly InvoiceIssuer issuer = new(
            new PostgresOutbox<DapperModule>(Billing.OutboxTable)
        );

        public override Task IssueInvoiceAsync(
            DbTransaction transaction,
            OutgoingMessage message
        ) =>
            issuer.IssueAsync(
                transaction,
                new Invoice(message.MessageId, message.Payload.GetProperty("amount").GetDecimal()),
                message,
                TestContext.Current.CancellationToken
            );

        public override IInboxHandler<DapperModule> InvoiceHandler() => new OrderPlacedHandler();
    }
}
