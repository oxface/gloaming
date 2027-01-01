using System.Data;
using Gloaming.Agents.Behaviour;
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
}
