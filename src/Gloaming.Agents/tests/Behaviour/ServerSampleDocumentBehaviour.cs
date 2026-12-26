using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

// How a second writer waits on a database with concurrent writers. A single-writer database refuses
// it when it begins.
public abstract class ServerSampleDocumentBehaviour(TestDatabase provider)
    : SampleDocumentBehaviour(provider)
{
    // The document lock fails once the second writer's bounded wait elapses.
    protected override async Task AssertSecondWriterRefusedAsync(string connection)
    {
        await using var second = Open(connection);
        await using var transaction = await second.Database.BeginTransactionAsync(Token);
        await second.Database.ExecuteSqlRawAsync(Provider.LockWaitSql(100), Token);
        var refused = await Assert.ThrowsAnyAsync<Exception>(() =>
            LockDocumentAsync(second, Token)
        );
        AssertLockRefused(refused);
    }

    // How this database reports a lock wait that timed out.
    protected abstract void AssertLockRefused(Exception refused);
}
