using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The shared regeneration proofs, plus failures injected with a PostgreSQL SQLSTATE: a PL/pgSQL
// trigger can raise 40001 and 40P01, while SQL Server cannot raise its deadlock error 1205 and
// SQLite has no such code.
public sealed class PostgresRegenerationTests(PostgreSqlFixture postgres)
    : RegenerationBehaviour(new PostgreSqlDatabase(postgres))
{
    // ADR 0005: only a stale header or a lost insert retries. Npgsql 11 reports 40001 and 40P01
    // as DbUpdateConcurrencyException; neither is a competing stream writer. 23514 is the control.
    // A consumer's classifier that itself throws recognizes no lost race.
    [Theory]
    [InlineData("40001", false)]
    [InlineData("40P01", false)]
    [InlineData("23514", false)]
    [InlineData("23514", true)]
    public async Task DatabaseFailure_WithoutACompetingWriter_IsThrownWithoutRetry(
        string sqlState,
        bool brokenClassifier
    )
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(
            Provider,
            connection,
            $"""
            CREATE FUNCTION ledger.refuse() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected' USING ERRCODE = '{sqlState}'; END; $$;
            CREATE TRIGGER refuse BEFORE UPDATE ON ledger.event_streams
            FOR EACH ROW EXECUTE FUNCTION ledger.refuse();
            """
        );
        var native = new SaveObservation(Isolation);
        await using var container = Services(connection, native).BuildServiceProvider();

        var options = new AggregateRegenerationOptions
        {
            MaxAttempts = 2,
            UniqueViolations = brokenClassifier ? new BrokenClassifier() : null,
        };
        var save = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            Executor(container).RegenerateAsync(id, options, cancellationToken: Token)
        );

        Assert.NotEmpty(save.Entries);
        Assert.Equal(
            sqlState,
            Assert.IsAssignableFrom<DbException>(save.GetBaseException()).SqlState
        );
        Assert.False(EventStreamConflicts.IsStreamConflict(save));
        Assert.Single(native.Contexts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(Provider, connection, id);
    }

    private sealed class BrokenClassifier : IUniqueViolationClassifier
    {
        public bool IsUniqueViolation(DbException exception) =>
            throw new NotSupportedException("Injected classifier failure.");
    }
}
