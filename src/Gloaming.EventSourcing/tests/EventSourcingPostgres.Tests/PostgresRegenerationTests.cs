using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The shared regeneration proofs, plus failures injected with a PostgreSQL SQLSTATE: a PL/pgSQL
// trigger can raise 40001 and 40P01, while SQL Server cannot raise its deadlock error 1205 and
// SQLite has no such code.
public sealed class PostgresRegenerationTests(PostgreSqlFixture postgres)
    : RegenerationTests(new PostgreSqlDatabase(postgres))
{
    // ADR 0005: only a stale header or a lost insert retries. Npgsql 11 reports 40001 and 40P01
    // as DbUpdateConcurrencyException; neither is a competing stream writer. 23514 is the control.
    [Theory]
    [InlineData("40001")]
    [InlineData("40P01")]
    [InlineData("23514")]
    public async Task ADatabaseFailureWithoutACompetingWriterFailsWithoutRetry(string sqlState)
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

        var result = await Executor(container)
            .RegenerateAsync(id, new() { MaxAttempts = 2 }, cancellationToken: Token);

        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        var save = Assert.IsAssignableFrom<DbUpdateException>(result.Error);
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
}
