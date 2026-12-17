using System.Data.Common;
using Dapper;
using Gloaming.Messaging;

namespace Gloaming.Samples.Messaging.Dapper;

// The store key: a marker type the module declares. Gloaming never resolves it; it only names
// this module's outbox and inbox. No DbContext exists in this sample.
public sealed class DapperModule;

// The module's tables. The DDL that creates them is the module's own migration
// (BillingMigration), not something Gloaming runs.
public static class Billing
{
    public static StorageTable OutboxTable { get; } = new("billing", "outbox");
    public static StorageTable InboxTable { get; } = new("billing", "inbox");
}

public sealed record Invoice(Guid Id, decimal Amount);

// Produce: the invoice row and its message are written on the caller's transaction, so the
// caller's commit keeps both and its rollback discards both. The caller opens the connection,
// begins the transaction and commits only when every write in it succeeded.
public sealed class InvoiceIssuer(IOutbox<DapperModule> outbox)
{
    public async Task IssueAsync(
        DbTransaction transaction,
        Invoice invoice,
        OutgoingMessage issued,
        CancellationToken cancellationToken
    )
    {
        await transaction.Connection!.ExecuteAsync(
            new CommandDefinition(
                "INSERT INTO billing.invoices (id, amount) VALUES (@Id, @Amount)",
                invoice,
                transaction,
                cancellationToken: cancellationToken
            )
        );
        await outbox.EnqueueAsync(transaction, issued, cancellationToken);
    }
}

// Consume: the handler writes on the delivery's transaction, which the inbox processor runs in
// the caller's transaction. The processor marks the delivery processed in that transaction, or
// rolls the write back to its savepoint when the handler throws.
public sealed class OrderPlacedHandler : IInboxHandler<DapperModule>
{
    public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        // The application's own decoding of an admitted payload.
        var invoice = new Invoice(
            delivery.Message.MessageId,
            delivery.Message.Payload.GetProperty("amount").GetDecimal()
        );
        return delivery.Transaction.Connection!.ExecuteAsync(
            new CommandDefinition(
                "INSERT INTO billing.invoices (id, amount) VALUES (@Id, @Amount)",
                invoice,
                delivery.Transaction,
                cancellationToken: cancellationToken
            )
        );
    }
}
