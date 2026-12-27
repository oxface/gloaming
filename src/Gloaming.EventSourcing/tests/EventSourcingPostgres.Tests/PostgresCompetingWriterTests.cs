using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Update;
using Npgsql;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The shared competing-writer proofs, plus the SQLSTATE rules EventStreamConflicts applies. 40001
// and 40P01 are PostgreSQL's serialization-failure and deadlock codes, and only Npgsql's
// exceptions can be built carrying them.
public sealed class PostgresCompetingWriterTests(PostgreSqlFixture postgres)
    : CompetingWriterBehaviour(new PostgreSqlDatabase(postgres))
{
    // Npgsql reports SQLSTATE 23505, so the overload without a classifier recognizes a lost insert.
    [Fact]
    public async Task LostCreation_WithoutAClassifier_IsAStreamConflictOnPostgres()
    {
        var failure = await LoseCreationAsync();

        Assert.True(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
    }

    // 40001 and 40P01 stay excluded wherever they sit in the inner chain, including beneath a
    // DbException wrapper that carries no SQLSTATE. The 23514 rows keep the concurrency answer.
    [Theory]
    [InlineData("40001", "direct", false)]
    [InlineData("40P01", "direct", false)]
    [InlineData("40001", "ordinary", false)]
    [InlineData("40P01", "ordinary", false)]
    [InlineData("40001", "stateless", false)]
    [InlineData("40P01", "stateless", false)]
    [InlineData("23514", "direct", true)]
    [InlineData("23514", "stateless", true)]
    public void ConcurrencyFailure_WrappingASqlState_IsAStreamConflictExceptFor40001And40P01(
        string sqlState,
        string wrapper,
        bool conflict
    )
    {
        using var database = Open(Provider, Provider.UnreachableConnection);
        database.Add(new LedgerStream { Id = Guid.NewGuid(), StreamType = "ledger" });
        var entries = database
            .GetService<IUpdateAdapterFactory>()
            .Create()
            .GetEntriesToSave()
            .ToArray();
        var cause = new PostgresException("injected", "ERROR", "ERROR", sqlState);
        Exception inner = wrapper switch
        {
            "ordinary" => new InvalidOperationException("wrapper", cause),
            "stateless" => new NpgsqlException("wrapper", cause),
            _ => cause,
        };
        if (wrapper == "stateless")
            Assert.Null(Assert.IsType<NpgsqlException>(inner).SqlState);

        var failure = new DbUpdateConcurrencyException("injected", inner, entries);

        Assert.Same(cause, failure.GetBaseException());
        Assert.IsType<LedgerStream>(Assert.Single(failure.Entries).Entity);
        Assert.Equal(conflict, EventStreamConflicts.IsStreamConflict(failure));
    }
}
