namespace Gloaming.Messaging.StorageBehaviour;

// A database whose transactions write concurrently and lock rows.
public abstract class ServerSchedulingHarness<TStore>(StorageHarness<TStore> storage)
    : SchedulingHarness<TStore>(storage)
{
    // Counts this database's sessions that wait for another session's lock.
    protected abstract string BlockedSessionsSql { get; }

    public sealed override async Task WaitUntilBlockedAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            await using var command = Storage.Reads.CreateCommand();
            command.CommandText = BlockedSessionsSql;
            object? blocked = await command.ExecuteScalarAsync(timeout.Token);
            if (Convert.ToInt64(blocked, System.Globalization.CultureInfo.InvariantCulture) > 0)
                return;

            await Task.Delay(20, timeout.Token);
        }
    }
}
