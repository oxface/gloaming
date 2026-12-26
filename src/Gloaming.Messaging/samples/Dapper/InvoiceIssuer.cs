using System.Data.Common;
using Dapper;
using Gloaming.Messaging;

namespace Gloaming.Samples.Messaging.Dapper;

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
