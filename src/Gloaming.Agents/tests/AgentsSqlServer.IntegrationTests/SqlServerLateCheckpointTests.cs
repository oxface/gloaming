using System.Data;
using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.SqlServer.IntegrationTests;

// Why the guide has the cutoff lie further back than twice the longest transaction that writes
// checkpoints. A cutoff at minute 50 breaks the rule, because the late transaction began to read before
// minute 2 and is still open.
public sealed class SqlServerLateCheckpointTests(SqlServerFixture sqlServer)
    : CheckpointRemovalProof(new SqlServerDatabase(sqlServer))
{
    [Fact]
    public async Task Write_FromAViewOlderThanARemovedCheckpoint_IsRefusedAsAnUpdateConflict()
    {
        var connection = await DatabaseAsync();

        var refused = await WriteFromAnOlderViewAsync(connection, async database =>
        {
            await database.Database.ExecuteSqlRawAsync(
                "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON",
                Token
            );
            return await database.Database.BeginTransactionAsync(IsolationLevel.Snapshot, Token);
        });

        Assert.NotNull(refused);
        Assert.Equal(3960, Assert.IsType<SqlException>(refused.GetBaseException()).Number);
        Assert.Equal(["third"], await RemainingAsync(connection));
    }

    [Fact]
    public async Task Write_ThatChoseItsSequenceBeforeARemovedCheckpoint_IsStoredBeforeTheNewerOne()
    {
        var connection = await DatabaseAsync();

        Assert.Null(await WriteBesideOthersAsync(connection));

        Assert.Equal(["late", "third"], await RemainingAsync(connection));
    }

    // With a cutoff from before the late write read, the checkpoint that has its sequence is left.
    [Fact]
    public async Task Write_WithACutoffFromBeforeItsView_IsRefusedByTheUniqueIndex()
    {
        var connection = await DatabaseAsync();

        var refused = await WriteBesideOthersAsync(connection, before: 2);

        Assert.IsType<DbUpdateException>(refused);
        Assert.Equal(["second", "third"], await RemainingAsync(connection));
    }
}
