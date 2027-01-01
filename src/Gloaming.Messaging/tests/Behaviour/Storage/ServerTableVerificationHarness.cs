using System.Data.Common;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.StorageBehaviour;

// A server database's part of the table verification suite. Its catalog can hold a constraint or
// an index that is not in force, and another session sees the verification wait.
public abstract class ServerTableVerificationHarness : TableVerificationHarness
{
    // For a table from the given outbox text: each statement that takes a constraint or an index out
    // of force, what the difference then names, and the statement that puts it back.
    public abstract IReadOnlyList<(string Disable, string[] Names, string Enable)> OutOfForce(
        string outboxSql
    );

    // What a transaction of another session does so that the verification of the table waits for
    // it.
    public abstract string HoldVerificationSql(string quotedTable);

    // Waits until a session of this database waits for another session's lock.
    public abstract Task WaitForBlockedSessionAsync();

    public sealed override async Task<DbConnection> HoldVerificationAsync(string quotedTable)
    {
        var token = TestContext.Current.CancellationToken;
        var holder = await OpenAsync();
        try
        {
            await using var hold = holder.CreateCommand();
            hold.Transaction = await holder.BeginTransactionAsync(token);
            hold.CommandText = HoldVerificationSql(quotedTable);
            await hold.ExecuteNonQueryAsync(token);
            return holder;
        }
        catch
        {
            await holder.DisposeAsync();
            throw;
        }
    }

    public sealed override async Task CancelOnceItWaitsAsync(
        Func<Task> verification,
        CancellationTokenSource caller
    )
    {
        var waiting = verification();
        await WaitForBlockedSessionAsync();
        await CancelledWait.CancelAsync(waiting, caller);
    }
}
