using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The shared competing-writer proofs, plus the classification limit SqlClient sets.
public sealed class SqlServerCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour(new SqlServerDatabase(sqlServer))
{
    // SqlClient leaves DbException.SqlState null, so only the database's own rule recognizes a
    // lost insert here (docs/compatibility.md).
    [Fact]
    public async Task LostCreation_WithoutAClassifier_IsNotAStreamConflictOnSqlServer()
    {
        var failure = await LoseCreationAsync();

        Assert.False(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
    }
}
