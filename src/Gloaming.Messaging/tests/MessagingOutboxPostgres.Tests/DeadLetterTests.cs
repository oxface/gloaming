using Gloaming.Tests.Infrastructure;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.Tests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

public sealed class DeadLetterTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task OutboxRedrive_CompetingAtOneRevision_IsAppliedOnceWhileInspectionDoesNotWait()
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await FailAsync(connection, Stop);
        var stopped = (
            await StoreAsync(connection, store =>
                store.GetAsync("exports", message.MessageId, Token)
            )
        )!;
        await using var owner = new NpgsqlConnection(connection);
        await owner.OpenAsync(Token);
        await using var transaction = await owner.BeginTransactionAsync(Token);
        await using (
            var command = new NpgsqlCommand(
                "SELECT message_id FROM messages.pending FOR UPDATE",
                owner,
                transaction
            )
        )
            await command.ExecuteScalarAsync(Token);
        string operatorConnection = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "competing-operators",
        }.ConnectionString;
        var first = StoreAsync(operatorConnection, store =>
            store.RedriveAsync("exports", message.MessageId, stopped.Revision, Token)
        );
        var second = StoreAsync(operatorConnection, store =>
            store.RedriveAsync("exports", message.MessageId, stopped.Revision, Token)
        );
        try
        {
            await PostgreSqlSessions.WaitForBlockedAsync(
                connection,
                count: 2,
                applicationName: "competing-operators",
                cancellationToken: Token
            );
            Assert.Equal(
                stopped,
                await StoreAsync(connection, store =>
                    store.GetAsync("exports", message.MessageId, Token)
                )
            );
            await transaction.CommitAsync(Token);
            var results = await Task.WhenAll(first, second);
            Assert.Single(results, result => result == DeadLetterRedriveResult.Redriven);
            Assert.Single(results, result => result == DeadLetterRedriveResult.NotApplied);
        }
        finally
        {
            await transaction.DisposeAsync();
        }

        await FailAsync(connection, Stop);
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await StoreAsync(connection, store =>
                store.RedriveAsync("exports", message.MessageId, stopped.Revision, Token)
            )
        );
        var again = await ReadAsync(connection, message.MessageId);
        Assert.NotNull(again.DeadLetteredAt);
        Assert.Equal(1, again.RedriveCount);
    }

    [Fact]
    public async Task OutboxRedrive_UnderSelectOnlyOrOperatorGrants_IsAppliedOnlyForTheOperator()
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await FailAsync(connection, Stop);
        string login = "inspect_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"CREATE ROLE {login} LOGIN PASSWORD 'proof-only' NOSUPERUSER NOBYPASSRLS; GRANT USAGE ON SCHEMA messages TO {login}; GRANT SELECT ON messages.pending TO {login}"
        );
        string readOnly = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = login,
            Password = "proof-only",
        }.ConnectionString;
        var item = (
            await StoreAsync(readOnly, store => store.GetAsync("exports", message.MessageId, Token))
        )!;
        Assert.Single(
            (await StoreAsync(readOnly, store => store.ListAsync("exports", new(), Token))).Items
        );
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            StoreAsync(readOnly, store =>
                store.RedriveAsync("exports", message.MessageId, item.Revision, Token)
            )
        );
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(item.Revision, (await ReadAsync(connection, message.MessageId)).Revision);

        string operatorLogin = "operator_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE {operatorLogin} LOGIN PASSWORD 'proof-operator' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA messages TO {operatorLogin};
            GRANT SELECT (message_id, route_key, message_name, schema_version, revision, attempts,
                failure_count, failures_since_redrive, queued_at, dead_lettered_at, last_failure_code,
                last_failed_at, redrive_count, last_redriven_at, dispatched_at, lease_token, lease_until)
                ON messages.pending TO {operatorLogin};
            GRANT UPDATE (dead_lettered_at, available_at, failures_since_redrive, revision,
                redrive_count, last_redriven_at) ON messages.pending TO {operatorLogin};
            """
        );
        string authorized = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = operatorLogin,
            Password = "proof-operator",
        }.ConnectionString;
        Assert.Single(
            (await StoreAsync(authorized, store => store.ListAsync("exports", new(), Token))).Items
        );
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await StoreAsync(authorized, store =>
                store.RedriveAsync("exports", message.MessageId, item.Revision, Token)
            )
        );
        await using var operatorConnection = new NpgsqlConnection(authorized);
        await operatorConnection.OpenAsync(Token);
        await using var forbidden = new NpgsqlCommand(
            "SELECT payload FROM messages.pending",
            operatorConnection
        );
        Assert.Equal(
            PostgresErrorCodes.InsufficientPrivilege,
            (
                await Assert.ThrowsAsync<PostgresException>(() =>
                    forbidden.ExecuteScalarAsync(Token)
                )
            ).SqlState
        );
    }

    // The grants docs/outbox-recovery.md names for a discard, without those of a redrive.
    [Fact]
    public async Task OutboxDiscard_UnderTheDocumentedGrants_NeedsDeleteAndNoUpdate()
    {
        string connection = await DatabaseAsync(postgres);
        var message = await EnqueueAsync(connection);
        await FailAsync(connection, Stop);
        long revision = (await ReadAsync(connection, message.MessageId)).Revision;
        string login = "discard_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE {login} LOGIN PASSWORD 'proof-only' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA messages TO {login};
            GRANT SELECT (route_key, message_id, revision, dispatched_at, dead_lettered_at,
                lease_token, lease_until) ON messages.pending TO {login};
            """
        );
        string runtime = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = login,
            Password = "proof-only",
        }.ConnectionString;

        var refused = await Assert.ThrowsAsync<PostgresException>(DiscardAsync);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        await SqlAsync(connection, $"GRANT DELETE ON messages.pending TO {login}");
        Assert.Equal(DeadLetterDiscardResult.Discarded, await DiscardAsync());
        Assert.Equal(DeadLetterDiscardResult.NotApplied, await DiscardAsync());

        Task<DeadLetterDiscardResult> DiscardAsync() =>
            StoreAsync(runtime, store =>
                store.DiscardAsync("exports", message.MessageId, revision, Token)
            );
    }
}
