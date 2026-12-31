using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Gloaming.Agents.Tests;

// Keeps the checkpoints of one test.
internal sealed class MemoryCheckpointStore : JsonCheckpointStore
{
    private readonly List<(
        CheckpointInfo Key,
        CheckpointInfo? Parent,
        JsonElement Value
    )> _stored = [];

    public int Writes { get; private set; }

    // Called with the number of each write, from 1. What it throws leaves the store before a task
    // is returned; a task that it returns fails the task of the write.
    public Func<int, Task>? BeforeWrite { get; set; }

    public override ValueTask<CheckpointInfo> CreateCheckpointAsync(
        string sessionId,
        JsonElement value,
        CheckpointInfo? parent = null
    )
    {
        Writes++;
        return StoreAsync(BeforeWrite?.Invoke(Writes) ?? Task.CompletedTask);

        async ValueTask<CheckpointInfo> StoreAsync(Task before)
        {
            await before;
            var key = new CheckpointInfo(sessionId, Guid.NewGuid().ToString("N"));
            _stored.Add((key, parent, value.Clone()));
            return key;
        }
    }

    public override ValueTask<JsonElement> RetrieveCheckpointAsync(
        string sessionId,
        CheckpointInfo key
    ) => ValueTask.FromResult(_stored.Single(x => x.Key == key).Value);

    public override ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(
        string sessionId,
        CheckpointInfo? withParent = null
    ) =>
        ValueTask.FromResult<IEnumerable<CheckpointInfo>>([
            .. _stored
                .Where(x =>
                    x.Key.SessionId == sessionId && (withParent is null || x.Parent == withParent)
                )
                .Select(x => x.Key),
        ]);
}
