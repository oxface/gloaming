using System.Data;
using Gloaming.Agents.Behaviour;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.SqlServer.IntegrationTests;

public sealed class SqlServerCompetingRemovalTests(SqlServerFixture sqlServer)
    : CompetingRemovalBehaviour(new SqlServerDatabase(sqlServer))
{
    // Of SQL Server's levels, only Snapshot gives the late append an older view while the others write.
    // EF wraps an update conflict, which SqlClient reports as transient.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Append_FromAnOlderViewOfTheConversation_IsRefused(bool removes)
    {
        var refused = await RefuseAppendFromAnOlderViewAsync(
            async database =>
            {
                await database.Database.ExecuteSqlRawAsync(
                    "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON",
                    Token
                );
                return await database.Database.BeginTransactionAsync(
                    IsolationLevel.Snapshot,
                    Token
                );
            },
            database => database.Database.BeginTransactionAsync(Token),
            removes
        );

        Assert.IsAssignableFrom<DbUpdateException>(
            refused is InvalidOperationException ? refused.InnerException : refused
        );
        Assert.IsType<SqlException>(refused.GetBaseException());
    }

    // EF makes no savepoint while multiple active result sets are on, so the refused append has written
    // its entry, and only the caller's rollback takes it back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedAppend_RolledBackWithMultipleActiveResultSets_LeavesNoEntry(
        bool startsWithAHead
    ) =>
        Assert.IsAssignableFrom<DbUpdateException>(
            await RefuseOverlappingAppendAsync(
                database => database.Database.BeginTransactionAsync(Token),
                removes: true,
                startsWithAHead,
                connection =>
                    new SqlConnectionStringBuilder(connection)
                    {
                        MultipleActiveResultSets = true,
                    }.ConnectionString,
                async late =>
                {
                    long[] written = [2, 3];
                    Assert.Equal(
                        written,
                        await late.Set<ConversationEntry>()
                            .OrderBy(x => x.Sequence)
                            .Select(x => x.Sequence)
                            .ToArrayAsync(Token)
                    );
                }
            )
        );
}
