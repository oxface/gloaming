namespace Gloaming.Messaging;

internal sealed class FixedRecurringGenerations<TStore>(
    IReadOnlyList<RecurringGeneration> generations
) : IRecurringGenerationSource<TStore>
{
    public Task<IReadOnlyList<RecurringGeneration>> ListGenerationsAsync(
        CancellationToken cancellationToken
    ) => Task.FromResult(generations);
}
