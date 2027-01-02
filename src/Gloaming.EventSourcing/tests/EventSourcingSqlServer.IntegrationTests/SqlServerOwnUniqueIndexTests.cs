using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The shared proofs, plus the limit for a new stream.
public sealed class SqlServerOwnUniqueIndexTests(SqlServerFixture sqlServer)
    : OwnUniqueIndexBehaviour(new SqlServerDatabase(sqlServer))
{
    // The limit, not the wish: every named row is an insert, as in a lost creation, and only the
    // error's text names the index.
    [Theory]
    [InlineData(Mapping.StateIndex)]
    [InlineData(Mapping.HeaderIndex)]
    public async Task OwnIndex_ViolatedByANewStream_IsTakenForAStreamConflictOnSqlServer(
        Mapping mapping
    )
    {
        string connection = await CreateAsync(mapping);

        var failure = await ViolateByCreationAsync(mapping, connection);

        Assert.Equal(2601, Assert.IsType<SqlException>(failure.InnerException).Number);
        Assert.True(IsStreamConflict(failure), Chain(failure));
    }
}
