namespace Gloaming.Messaging;

internal sealed class FixedDueIntentScopes<TStore>(IReadOnlyList<string> scopeKeys)
    : IDueIntentScopeSource<TStore>
{
    public Task<IReadOnlyList<string>> ListScopesAsync(CancellationToken cancellationToken) =>
        Task.FromResult(scopeKeys);
}
