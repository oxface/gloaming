namespace Gloaming.Messaging.StorageBehaviour;

// Writes the invoice, then waits for the test while its step holds the delivery.
public sealed class BlockingHandler<TStore>(StorageHarness<TStore> harness) : IInboxHandler<TStore>
{
    private readonly IInboxHandler<TStore> writer = harness.InvoiceHandler();
    private readonly TaskCompletionSource<IncomingMessage> entered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource release = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public Task<IncomingMessage> Entered => entered.Task;

    public void Release() => release.TrySetResult();

    public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        await writer.HandleAsync(delivery, cancellationToken);
        entered.SetResult(delivery.Message);
        await release.Task.WaitAsync(cancellationToken);
    }
}
