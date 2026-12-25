using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

public sealed class TableVerificationCancellationTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The verification reads only the catalog, so it waits for the catalog's own table.
    [Fact]
    public async Task TableVerification_CancelledWhileItsStatementWaits_ThrowsOperationCanceled()
    {
        var (connection, holder) =
            await NpgsqlHarness<NpgsqlStorageTests.Billing>.CreateDatabaseAsync(
                postgres,
                PostgresBilling.Ddl
            );
        await using var held = holder;
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var holding = await holder.BeginTransactionAsync(Token);
        await using (
            var hold = new NpgsqlCommand(
                "LOCK TABLE pg_catalog.pg_attrdef IN ACCESS EXCLUSIVE MODE",
                holder
            )
        )
            await hold.ExecuteNonQueryAsync(Token);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = PostgresMessagingSchema.VerifyInboxTableAsync(
            session,
            PostgresBilling.Inbox,
            caller.Token
        );
        await PostgreSqlSessions.WaitForBlockedAsync(connection, cancellationToken: Token);
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
}
