using System.Text.Json;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxRecoveryProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class DeadLetterTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task OutboxDeadLetterPages_LettersRedrivenAfterAPageContinuation_LeaveThePages()
    {
        string connection = await DatabaseAsync(postgres);
        for (int index = 0; index < 4; index++)
        {
            await EnqueueAsync(connection);
            await FailAsync(connection, Stop);
        }

        var first = await StoreAsync(connection, store =>
            store.ListAsync("exports", new(PageSize: 2), Token)
        );
        var rest = await StoreAsync(connection, store =>
            store.ListAsync("exports", new(After: first.NextCursor), Token)
        );
        Assert.Equal(2, rest.Items.Count);
        foreach (var row in rest.Items)
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await StoreAsync(connection, store =>
                    store.RetryAsync("exports", row.MessageId, row.Revision, Token)
                )
            );

        Assert.Empty(
            (
                await StoreAsync(connection, store =>
                    store.ListAsync("exports", new(After: first.NextCursor), Token)
                )
            ).Items
        );
        Assert.Null(
            await StoreAsync(connection, store =>
                store.GetAsync("exports", rest.Items[0].MessageId, Token)
            )
        );
    }

    [Fact]
    public void OutboxDeadLetter_PublicProperties_OmitPayloadTenantTraceCorrelationAndLeaseToken()
    {
        var names = typeof(OutboxDeadLetter).GetProperties().Select(property => property.Name);
        Assert.Empty(
            names.Intersect([
                "Payload",
                "TenantKey",
                "TraceParent",
                "TraceState",
                "CorrelationId",
                "CausationId",
                "LeaseToken",
                "Exception",
            ])
        );
    }

    [Fact]
    public async Task OutboxDeadLetterPageContinuation_FromAnotherTableWithIdenticalRows_IsRejected()
    {
        string connection = await DatabaseAsync(postgres);
        for (int i = 0; i < 3; i++)
        {
            await EnqueueAsync(connection);
            await FailAsync(connection, Stop);
        }

        // Identical rows in the same-named table of another schema and another table of the
        // same schema: only table identity distinguishes their continuations.
        await SqlAsync(
            connection,
            """
            CREATE SCHEMA archive;
            CREATE TABLE archive.pending (LIKE messages.pending INCLUDING ALL);
            INSERT INTO archive.pending SELECT * FROM messages.pending;
            CREATE TABLE messages.pending_archive (LIKE messages.pending INCLUDING ALL);
            INSERT INTO messages.pending_archive SELECT * FROM messages.pending;
            """
        );
        Func<DeadLetterQuery, Task<DeadLetterPage<OutboxDeadLetter>>>[] tables =
        [
            query => ListAsync<OutboxConsumer>(connection, Table, query),
            query => ListAsync<ArchiveSchemaOutbox>(connection, new("archive", "pending"), query),
            query =>
                ListAsync<ArchiveTableOutbox>(
                    connection,
                    new("messages", "pending_archive"),
                    query
                ),
        ];
        var firsts = new List<DeadLetterPage<OutboxDeadLetter>>();
        foreach (var list in tables)
        {
            var first = await list(new(2, "review"));
            var rest = await list(new(2, "review", first.NextCursor));
            var all = await list(new(3, "review"));
            Assert.Equal(all.Items, first.Items.Concat(rest.Items));
            Assert.Null(rest.NextCursor);
            Assert.Null(all.NextCursor);
            firsts.Add(first);
        }

        Assert.All(firsts, page => Assert.Equal(firsts[0].Items, page.Items));
        for (int issued = 0; issued < tables.Length; issued++)
        for (int presented = 0; presented < tables.Length; presented++)
            if (issued != presented)
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    tables[presented](new(2, "review", firsts[issued].NextCursor))
                );
    }

    // The caller opens storage when it begins the transaction; the reader rejects invalid
    // arguments and a requested cancellation before it uses that transaction.
    [Theory]
    [InlineData(0, null, null)]
    [InlineData(101, null, null)]
    [InlineData(1, " ", null)]
    [InlineData(1, null, "garbage")]
    public async Task OutboxDeadLetterQuery_WithAnInvalidSizeCodeOrPageContinuation_IsRejectedBeforeUsingTheTransaction(
        int size,
        string? code,
        string? cursor
    )
    {
        await using var provider = UnavailableReader();
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxDeadLetters<OutboxConsumer>>();
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            store.ListAsync(new UnusableTransaction(), "exports", new(size, code, cursor), Token)
        );
    }

    [Fact]
    public async Task OutboxDeadLetterCall_CancelledOrInvalid_ThrowsBeforeUsingTheTransaction()
    {
        await using var provider = UnavailableReader();
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxDeadLetters<OutboxConsumer>>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ListAsync(new UnusableTransaction(), "exports", new(), cancelled.Token)
        );
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            store.RetryAsync(new UnusableTransaction(), "exports", Guid.Empty, 0, Token)
        );
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            store.RetryAsync(new UnusableTransaction(), "exports", Guid.NewGuid(), -1, Token)
        );
    }

    private static ServiceProvider UnavailableReader()
    {
        var services = new ServiceCollection();
        services.AddDbContext<OutboxConsumer>(options =>
            options.UseNpgsql("Host=unavailable;Database=unused;Username=unused")
        );
        services.AddPostgresOutboxDeadLetters<OutboxConsumer>(Table);
        return services.BuildServiceProvider();
    }

    private sealed class UnusableTransaction : System.Data.Common.DbTransaction
    {
        private const string Used = "The reader used the transaction.";

        public override System.Data.IsolationLevel IsolationLevel =>
            throw new InvalidOperationException(Used);

        protected override System.Data.Common.DbConnection DbConnection =>
            throw new InvalidOperationException(Used);

        public override void Commit() => throw new InvalidOperationException(Used);

        public override void Rollback() => throw new InvalidOperationException(Used);
    }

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
            store.RetryAsync("exports", message.MessageId, stopped.Revision, Token)
        );
        var second = StoreAsync(operatorConnection, store =>
            store.RetryAsync("exports", message.MessageId, stopped.Revision, Token)
        );
        try
        {
            await WaitAsync(
                connection,
                "SELECT count(*) = 2 FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'competing-operators' AND cardinality(pg_blocking_pids(pid)) > 0"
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
                store.RetryAsync("exports", message.MessageId, stopped.Revision, Token)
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
                store.RetryAsync("exports", message.MessageId, item.Revision, Token)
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
                store.RetryAsync("exports", message.MessageId, item.Revision, Token)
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

    private static async Task<DeadLetterPage<OutboxDeadLetter>> ListAsync<TDbContext>(
        string connection,
        StorageTable table,
        DeadLetterQuery query
    )
        where TDbContext : DbContext
    {
        var services = new ServiceCollection();
        services.AddDbContext<TDbContext>(options => options.UseNpgsql(connection));
        services.AddPostgresOutboxDeadLetters<TDbContext>(table);
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var scope = provider.CreateAsyncScope();
        return await scope
            .ServiceProvider.OutboxDeadLetters<TDbContext>()
            .ListAsync("exports", query, Token);
    }

    // Further module stores, each keying the dead-letter reader of its own outbox table.
    public sealed class ArchiveSchemaOutbox(DbContextOptions<ArchiveSchemaOutbox> options)
        : DbContext(options);

    public sealed class ArchiveTableOutbox(DbContextOptions<ArchiveTableOutbox> options)
        : DbContext(options);
}
