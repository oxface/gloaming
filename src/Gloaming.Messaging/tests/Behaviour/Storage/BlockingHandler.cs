namespace Gloaming.Messaging.StorageBehaviour;

// Writes the invoice, then waits for the test while its step holds the delivery.
public sealed class BlockingHandler<TStore>(StorageHarness<TStore> harness) : IInboxHandler<TStore>
{
    private readonly IInboxHandler<TStore> _writer = harness.InvoiceHandler();
    private readonly TaskCompletionSource<IncomingMessage> _entered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _release = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public Task<IncomingMessage> Entered => _entered.Task;

    public void Release() => _release.TrySetResult();

    public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        await _writer.HandleAsync(delivery, cancellationToken);
        _entered.SetResult(delivery.Message);
        await _release.Task.WaitAsync(cancellationToken);
    }
}
