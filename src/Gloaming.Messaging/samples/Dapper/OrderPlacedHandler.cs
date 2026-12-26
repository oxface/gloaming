using Dapper;
using Gloaming.Messaging;

namespace Gloaming.Samples.Messaging.Dapper;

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
