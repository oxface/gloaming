using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Gloaming.Agents.Workflows;

/// <summary>Makes MAF report a checkpoint write that the store ended with a cancellation.</summary>
/// <remarks>
/// MAF writes a checkpoint inside its superstep. It drops an
/// <see cref="OperationCanceledException"/> from there and goes on, and reports every other
/// exception as a workflow error. What a restore throws leaves MAF as it is.
/// </remarks>
internal sealed class TurnCheckpointStore(ICheckpointStore<JsonElement> store)
    : ICheckpointStore<JsonElement>
{
    public async ValueTask<CheckpointInfo> CreateCheckpointAsync(
        string sessionId,
        JsonElement value,
        CheckpointInfo? parent = null
    )
    {
        try
        {
            return await store.CreateCheckpointAsync(sessionId, value, parent);
        }
        catch (OperationCanceledException cancellation)
        {
            throw new CheckpointWriteCancelledException(cancellation);
        }
    }

    public ValueTask<JsonElement> RetrieveCheckpointAsync(string sessionId, CheckpointInfo key) =>
        store.RetrieveCheckpointAsync(sessionId, key);

    public ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(
        string sessionId,
        CheckpointInfo? withParent = null
    ) => store.RetrieveIndexAsync(sessionId, withParent);
}
