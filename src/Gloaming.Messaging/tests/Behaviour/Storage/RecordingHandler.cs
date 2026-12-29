namespace Gloaming.Messaging.StorageBehaviour;

// Records each delivery, or fails when Failing is set, and writes nothing.
public sealed class RecordingHandler<TStore> : IInboxHandler<TStore>
{
    public List<IncomingMessage> Handled { get; } = [];
    public bool Failing { get; init; }

    public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        if (Failing)
            throw new InvalidOperationException("The invoice could not be issued.");

        Handled.Add(delivery.Message);
        return Task.CompletedTask;
    }
}
