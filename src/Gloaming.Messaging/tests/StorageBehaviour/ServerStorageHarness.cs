namespace Gloaming.Messaging.StorageBehaviour;

// A database whose transactions write concurrently and lock rows: a test can hold one writer and
// observe another waiting for it. CompetingWriterBehaviour needs this harness.
public abstract class ServerStorageHarness<TStore> : StorageHarness<TStore>
{
    // Waits until a session of this database waits for another session's lock.
    public abstract Task WaitForBlockedSessionAsync();

    public override Task RefuseWritesUnlessAsync(string table, string condition) =>
        ExecuteAsync($"ALTER TABLE {table} ADD CONSTRAINT refused_writes CHECK ({condition})");

    public override Task AllowWritesAsync(string table) =>
        ExecuteAsync($"ALTER TABLE {table} DROP CONSTRAINT refused_writes");
}
