namespace Gloaming.Messaging.StorageBehaviour;

// Writes an invoice through the harness's own handler, then runs AfterWrite, fails when Failing
// is set, or records the delivery.
public sealed class InvoiceHandler<TStore>(StorageHarness<TStore> harness) : IInboxHandler<TStore>
{
    private readonly IInboxHandler<TStore> _writer = harness.InvoiceHandler();

    public List<IncomingMessage> Handled { get; } = [];
    public bool Failing { get; set; }
    public Func<InboxDelivery, CancellationToken, Task>? AfterWrite { get; set; }

    public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        await _writer.HandleAsync(delivery, cancellationToken);
        if (AfterWrite is { } callback)
            await callback(delivery, cancellationToken);
        if (Failing)
            throw new InvalidOperationException("The invoice could not be issued.");

        Handled.Add(delivery.Message);
    }
}
