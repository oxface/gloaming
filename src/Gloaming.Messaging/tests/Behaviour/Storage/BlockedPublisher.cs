namespace Gloaming.Messaging.StorageBehaviour;

// Waits for the test inside one publication, then returns or fails.
public sealed class BlockedPublisher(bool fails = false) : IMessagePublisher
{
    private readonly TaskCompletionSource<OutgoingMessage> _entered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _release = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public Task<OutgoingMessage> Entered => _entered.Task;

    public bool Accepted { get; private set; }

    public void Release() => _release.TrySetResult();

    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        _entered.SetResult(message);
        await _release.Task.WaitAsync(cancellationToken);
        if (fails)
            throw new InvalidOperationException("The stale publisher failed.");

        Accepted = true;
    }
}
