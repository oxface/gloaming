namespace Gloaming.Messaging;

internal sealed class FixedOutboxRetentionRoutes<TStore>(IReadOnlyList<OutboxRetentionRoute> routes)
    : IOutboxRetentionSource<TStore>
{
    public Task<IReadOnlyList<OutboxRetentionRoute>> ListRoutesAsync(
        CancellationToken cancellationToken
    ) => Task.FromResult(routes);
}
