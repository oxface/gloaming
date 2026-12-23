namespace Gloaming.Messaging.StorageBehaviour;

// Waits for the test inside one publication, then returns or fails.
public sealed class BlockedPublisher(bool fails = false) : IMessagePublisher
{
    private readonly TaskCompletionSource<OutgoingMessage> entered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource release = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public Task<OutgoingMessage> Entered => entered.Task;

    public void Release() => release.TrySetResult();

    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        entered.SetResult(message);
        await release.Task.WaitAsync(cancellationToken);
        if (fails)
            throw new InvalidOperationException("The stale publisher failed.");
    }
}
