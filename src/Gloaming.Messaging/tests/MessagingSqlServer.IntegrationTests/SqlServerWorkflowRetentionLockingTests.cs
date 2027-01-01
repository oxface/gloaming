using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed class SqlServerWorkflowRetentionLockingTests(SqlServerFixture sqlServer)
    : ServerWorkflowRetentionBehaviour(new SqlServerWorkflowHarness(sqlServer))
{
    // Retention finds the oldest in the whole type, with no index on the time. What it keeps locked
    // are the rows of its batch: with a lock on each eligible row SQL Server would lock the table
    // instead, from some thousands on.
    //
    // With an index of the consumer's, as the guide describes it, the delete also locks one entry for
    // each row, which is all that the ownIndex cases prove. At this size SQL Server still reads the
    // clustered index to find the oldest, so no case covers a read through the consumer's index.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task WorkflowRetention_BesideThousandsOfEligibleWorkflows_LocksOnlyItsBatch(
        bool readCommittedSnapshot,
        bool ownIndex
    )
    {
        string connection = await Database();
        string table = Provider.Table(Processes.Schema, Processes.Name);
        await using (var setup = await Session.BeginAsync(this, connection))
        {
            await setup.ExecuteAsync(
                $"""
                INSERT INTO {table} (workflow_type, id, definition_version, version, status, initial_input, state, operations, completed_at)
                SELECT TOP (20000) N'workspace', NEWID(), 1, 2, 2, N'1', N'"' + REPLICATE(N'a', 200) + N'"', N'[]',
                    DATEADD(second, CHECKSUM(NEWID()) % 1000000, '2000-06-01')
                FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
                """
            );
            if (ownIndex)
                await setup.ExecuteAsync(
                    $"CREATE INDEX own_completed ON {table} (workflow_type, completed_at, id) WHERE completed_at IS NOT NULL"
                );

            await setup.Transaction.CommitAsync(Token);
        }

        await using (var owner = Provider.Connect(connection))
        {
            await owner.OpenAsync(Token);
            await using var option = owner.CreateCommand();
            option.CommandText =
                $"ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT {(readCommittedSnapshot ? "ON" : "OFF")} WITH ROLLBACK IMMEDIATE";
            await option.ExecuteNonQueryAsync(Token);
        }

        await using var retention = await Session.BeginAsync(this, connection);
        Assert.Equal(1000, await Delete(retention.Transaction, 1000));

        Assert.Equal(
            ownIndex ? 2000 : 1000,
            await retention.CountAsync(
                $"""
                SELECT COUNT(*) FROM sys.dm_tran_locks
                WHERE request_session_id = @@SPID AND request_status = 'GRANT'
                    AND (resource_type = 'KEY'
                        OR (resource_type = 'OBJECT' AND request_mode NOT IN ('IS', 'IX')
                            AND resource_associated_entity_id = OBJECT_ID('{table}')))
                """
            )
        );
        await retention.Transaction.CommitAsync(Token);
        await using var observer = Context(connection);
        Assert.Equal(19000, await Stored(observer));
    }

    // A shared lock is the weakest that a deletion waits for, and it admits the read that looks for
    // the oldest.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkflowRetention_BesideAReaderThatHoldsAWorkflow_PassesItWithoutWaiting(
        bool exclusive
    )
    {
        string connection = await Database();
        var keys = await CompleteSeveral(connection, 3);
        await using var holder = await Session.BeginAsync(this, connection);
        await holder.ExecuteAsync(
            $"""
            DECLARE @id uniqueidentifier;
            SELECT @id = id FROM {Provider.Table(Processes.Schema, Processes.Name)}
                WITH ({(exclusive ? "XLOCK" : "REPEATABLEREAD")}, ROWLOCK, FORCESEEK)
            WHERE workflow_type = N'workspace' AND id = '{keys[0].Id:D}'
            """
        );

        await using var retention = await Session.BeginAsync(this, connection);
        Assert.Equal(1, await Delete(retention.Transaction, 1));
        await retention.Transaction.CommitAsync(Token);

        Assert.Equal([true, false, true], await AreStored(connection, keys));
    }
}
