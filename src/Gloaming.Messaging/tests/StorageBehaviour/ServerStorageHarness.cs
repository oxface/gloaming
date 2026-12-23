namespace Gloaming.Messaging.StorageBehaviour;

// A database whose transactions write concurrently and lock rows: a test can hold one writer and
// observe another waiting for it. CompetingWriterBehaviour needs this harness.
public abstract class ServerStorageHarness<TStore> : StorageHarness<TStore>
{
    // Counts this database's sessions that wait for another session's lock.
    protected abstract string BlockedSessionsSql { get; }

    public async Task WaitForBlockedSessionAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            await using var command = Reads.CreateCommand();
            command.CommandText = BlockedSessionsSql;
            object? blocked = await command.ExecuteScalarAsync(timeout.Token);
            if (Convert.ToInt64(blocked, System.Globalization.CultureInfo.InvariantCulture) > 0)
                return;

            await Task.Delay(20, timeout.Token);
        }
    }

    public override Task RefuseWritesUnlessAsync(string table, string condition) =>
        ExecuteAsync($"ALTER TABLE {table} ADD CONSTRAINT refused_writes CHECK ({condition})");

    public override Task AllowWritesAsync(string table) =>
        ExecuteAsync($"ALTER TABLE {table} DROP CONSTRAINT refused_writes");
}
