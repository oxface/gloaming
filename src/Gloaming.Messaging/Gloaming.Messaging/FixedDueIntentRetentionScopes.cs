namespace Gloaming.Messaging;

internal sealed class FixedDueIntentRetentionScopes<TStore>(
    IReadOnlyList<DueIntentRetentionScope> scopes
) : IDueIntentRetentionSource<TStore>
{
    public Task<IReadOnlyList<DueIntentRetentionScope>> ListScopesAsync(
        CancellationToken cancellationToken
    ) => Task.FromResult(scopes);
}
