namespace Gloaming.Messaging.StorageBehaviour;

// A database whose transactions write concurrently and lock rows.
public abstract class ServerSchedulingHarness<TStore>(ServerStorageHarness<TStore> storage)
    : SchedulingHarness<TStore>(storage)
{
    private readonly ServerStorageHarness<TStore> _server = storage;

    public sealed override async Task WaitUntilBlockedAsync(Task competitor)
    {
        await _server.WaitForBlockedSessionAsync();
        Assert.False(competitor.IsCompleted);
    }
}
