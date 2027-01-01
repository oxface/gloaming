namespace Gloaming.Messaging;

internal sealed class FixedInboxRetentionLanes<TStore>(IReadOnlyList<InboxRetentionLane> lanes)
    : IInboxRetentionSource<TStore>
{
    public Task<IReadOnlyList<InboxRetentionLane>> ListLanesAsync(
        CancellationToken cancellationToken
    ) => Task.FromResult(lanes);
}
