using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Samples.Messaging.Dapper;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The storage harness of the Dapper sample: its migration creates the tables, its InvoiceIssuer
// writes each invoice and message, and its OrderPlacedHandler writes each consumed order's invoice.
internal sealed class DapperSampleHarness(string connection, Npgsql.NpgsqlConnection reads)
    : NpgsqlHarness<DapperModule>(connection, reads)
{
    // The sample's stores are bound to its own table identities, which name the tables the
    // suite reads.
    private readonly InvoiceIssuer _issuer = new(
        new PostgresOutbox<DapperModule>(Billing.OutboxTable)
    );

    public static new async Task<DapperSampleHarness> CreateAsync(PostgreSqlFixture postgres)
    {
        var (connection, reads) = await CreateDatabaseAsync(postgres, [BillingMigration.Sql]);
        return new(connection, reads);
    }

    public override Task IssueInvoiceAsync(DbTransaction transaction, OutgoingMessage message) =>
        _issuer.IssueAsync(
            transaction,
            new Invoice(message.MessageId, message.Payload.GetProperty("amount").GetDecimal()),
            message,
            TestContext.Current.CancellationToken
        );

    public override IInboxHandler<DapperModule> InvoiceHandler() => new OrderPlacedHandler();
}
