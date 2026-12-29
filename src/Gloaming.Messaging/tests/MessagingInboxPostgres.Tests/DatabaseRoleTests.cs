using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.Tests;

// What each database role may do with the inbox table, and what it is denied.
public sealed class DatabaseRoleTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task Intake_OfAReceiptRowSecurityHides_FailsAsAConcurrencyErrorWithoutAccepting()
    {
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        await using (var owner = Provider(connection))
            await ReceiveAsync(owner, message);

        await SqlAsync(connection, "UPDATE receiver.inbox SET tenant_key = 'beta'");
        string role = "inbox_hidden_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA receiver TO "{role}";
            GRANT SELECT, INSERT ON receiver.inbox TO "{role}";
            ALTER TABLE receiver.inbox ENABLE ROW LEVEL SECURITY;
            CREATE POLICY hidden_select ON receiver.inbox FOR SELECT TO "{role}" USING (tenant_key = 'alpha');
            CREATE POLICY admitted_insert ON receiver.inbox FOR INSERT TO "{role}" WITH CHECK (true);
            """
        );
        await using var provider = Provider(RoleConnection(connection, role));
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(Limits.WithoutWaiting);
        await Assert.ThrowsAsync<System.Data.DBConcurrencyException>(() =>
            scope
                .ServiceProvider.GetRequiredService<IInbox<InboxConsumer>>()
                .ReceiveAsync(transaction.GetDbTransaction(), "render", message, deadline.Token)
        );
        await transaction.CommitAsync(Token);
        await using var fresh = Context(connection);
        Assert.Single(await fresh.Set<InboxRow>().ToArrayAsync(Token));
    }

    // PostgreSQL lets a login lock a row only when it may update a column, and the policy for updates
    // admits the row. No processor reads last_redriven_at. The policy's check refuses the update that
    // the grant allows.
    [Fact]
    public async Task InboxRetentionRole_WithTheDocumentedGrants_DeletesOnlyAdmittedRowsAndIsDeniedPayloadAndUpdates()
    {
        string connection = await DatabaseAsync(postgres);
        await using var intake = Provider(connection);
        for (int i = 0; i < 4; i++)
            await ReceiveAsync(intake, Message());

        await SqlAsync(
            connection,
            """
            UPDATE receiver.inbox SET processed_at = '2020-01-01Z';
            UPDATE receiver.inbox SET tenant_key = 'beta' WHERE message_id = (SELECT message_id FROM receiver.inbox ORDER BY message_id LIMIT 1);
            UPDATE receiver.inbox SET producer_key = 'other' WHERE message_id = (SELECT message_id FROM receiver.inbox ORDER BY message_id OFFSET 1 LIMIT 1);
            UPDATE receiver.inbox SET processed_at = NULL WHERE message_id = (SELECT message_id FROM receiver.inbox ORDER BY message_id OFFSET 2 LIMIT 1);
            """
        );
        string role = "inbox_maintenance_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'proof' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOINHERIT;
            GRANT USAGE ON SCHEMA receiver TO "{role}";
            GRANT SELECT(subscription_key, producer_key, message_id, processed_at, dead_lettered_at), UPDATE(last_redriven_at), DELETE
                ON receiver.inbox TO "{role}";
            ALTER TABLE receiver.inbox ENABLE ROW LEVEL SECURITY;
            ALTER TABLE receiver.inbox FORCE ROW LEVEL SECURITY;
            CREATE POLICY maintenance_select ON receiver.inbox FOR SELECT TO "{role}"
                USING (tenant_key = 'alpha' AND subscription_key = 'render' AND producer_key = 'exports'
                    AND processed_at IS NOT NULL AND dead_lettered_at IS NULL);
            CREATE POLICY maintenance_lock ON receiver.inbox FOR UPDATE TO "{role}"
                USING (tenant_key = 'alpha' AND subscription_key = 'render' AND producer_key = 'exports'
                    AND processed_at IS NOT NULL AND dead_lettered_at IS NULL)
                WITH CHECK (false);
            CREATE POLICY maintenance_delete ON receiver.inbox FOR DELETE TO "{role}"
                USING (tenant_key = 'alpha' AND subscription_key = 'render' AND producer_key = 'exports'
                    AND processed_at IS NOT NULL AND dead_lettered_at IS NULL);
            """
        );
        string runtime = RoleConnection(connection, role);
        await using var database = new FilteredInbox(
            new DbContextOptionsBuilder<FilteredInbox>().UseNpgsql(runtime).Options
        );
        // This consumer filter hides the lane. Raw maintenance deliberately relies on native authority instead.
        Assert.Equal(0, await database.Set<InboxRow>().CountAsync(Token));
        foreach (
            string forbidden in new[]
            {
                "SELECT payload FROM receiver.inbox",
                "SELECT * FROM receiver.handled",
                "UPDATE receiver.inbox SET revision = revision + 1",
                "UPDATE receiver.inbox SET last_redriven_at = NULL",
                "INSERT INTO receiver.inbox DEFAULT VALUES",
            }
        )
            Assert.Equal(
                PostgresErrorCodes.InsufficientPrivilege,
                (
                    await Assert.ThrowsAsync<PostgresException>(() => SqlAsync(runtime, forbidden))
                ).SqlState
            );

        Assert.Equal(
            1,
            await database.DeleteProcessedAsync("render", "exports", Cutoff, 10, Token)
        );
        Assert.Equal(
            0,
            await database.Database.ExecuteSqlRawAsync("DELETE FROM receiver.inbox", Token)
        );

        await using var fresh = Context(connection);
        Assert.Equal(3, await fresh.Set<InboxRow>().CountAsync(Token));
        Assert.Single(
            await fresh.Set<InboxRow>().Where(row => row.ProcessedAt == null).ToArrayAsync(Token)
        );
    }

    // Each delivery role runs its library operations under the documented grants
    // (docs/inbox-recovery.md) and still cannot delete.
    [Theory]
    [InlineData("intake")]
    [InlineData("intake by column")]
    [InlineData("processor")]
    [InlineData("operator")]
    public async Task DeliveryRole_UnderTheDocumentedGrants_RunsItsOperationsButIsDeniedDelete(
        string kind
    )
    {
        string connection = await DatabaseAsync(postgres);
        string role = "inbox_" + Guid.NewGuid().ToString("N");
        string grant = kind switch
        {
            "intake" or "intake by column" => "INSERT",
            "processor" =>
                "UPDATE(processed_at, available_at, revision, failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)",
            _ =>
                "UPDATE(available_at, revision, dead_lettered_at, failures_since_redrive, redrive_count, last_redriven_at)",
        };
        string select =
            kind == "intake by column"
                ? "SELECT(subscription_key, producer_key, message_id, message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state, failure_count, failures_since_redrive)"
                : "SELECT";
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA receiver TO "{role}";
            GRANT {select}, {grant} ON receiver.inbox TO "{role}";
            GRANT INSERT ON receiver.handled TO "{role}";
            """
        );
        string runtime = RoleConnection(connection, role);
        switch (kind)
        {
            case "intake" or "intake by column":
            {
                await using var provider = Provider(runtime);
                var message = Message();
                Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(provider, message));
                Assert.Equal(
                    InboxReceiveResult.AlreadyReceived,
                    await ReceiveAsync(provider, message)
                );
                break;
            }
            case "processor":
            {
                var handled = Message();
                var failing = Message();
                await using (var owner = Provider(connection))
                {
                    await ReceiveAsync(owner, handled);
                    await ReceiveAsync(owner, failing);
                }

                await using var provider = Provider(
                    runtime,
                    new HandlerScenario
                    {
                        OnHandle = (database, message, _) =>
                        {
                            if (message.MessageId == failing.MessageId)
                                throw new IOException("handler failed");

                            database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                            return Task.CompletedTask;
                        },
                    }
                );
                Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
                Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
                await using var read = Context(connection);
                var rows = await read.Set<InboxRow>().AsNoTracking().ToArrayAsync(Token);
                Assert.NotNull(rows.Single(row => row.MessageId == handled.MessageId).ProcessedAt);
                Assert.Equal(
                    1,
                    rows.Single(row => row.MessageId == failing.MessageId).FailureCount
                );
                break;
            }
            default:
            {
                var message = Message();
                await using (var owner = Provider(connection))
                    await ReceiveAsync(owner, message);
                await SqlAsync(
                    connection,
                    "UPDATE receiver.inbox SET revision = 1, failure_count = 1, failures_since_redrive = 1, last_failed_at = clock_timestamp(), last_failure_code = 'review', dead_lettered_at = clock_timestamp()"
                );
                await using var read = Context(connection);
                var stopped = await read.Set<InboxRow>().AsNoTracking().SingleAsync(Token);
                var services = Services(runtime);
                services.AddPostgresInboxDeadLetters<InboxConsumer>(Inbox);
                await using var provider = services.BuildServiceProvider();
                await using var scope = provider.CreateAsyncScope();
                Assert.Equal(
                    DeadLetterRedriveResult.Redriven,
                    await scope
                        .ServiceProvider.InboxDeadLetters<InboxConsumer>()
                        .RedriveAsync(
                            "render",
                            "exports",
                            message.MessageId,
                            stopped.ReceiptId,
                            stopped.Revision,
                            Token
                        )
                );
                break;
            }
        }

        Assert.Equal(
            PostgresErrorCodes.InsufficientPrivilege,
            (
                await Assert.ThrowsAsync<PostgresException>(() =>
                    SqlAsync(runtime, "DELETE FROM receiver.inbox")
                )
            ).SqlState
        );
    }

    [Fact]
    public async Task InspectorRole_WithoutPayloadAccess_ListsOnlyWithTheReceiptIdGrantAndIsDeniedRedrive()
    {
        string connection = await DatabaseAsync(postgres);
        await using (var intake = Provider(connection))
            await ReceiveAsync(intake, Message());

        await SqlAsync(
            connection,
            """
            UPDATE receiver.inbox SET revision = 1, failure_count = 1, failures_since_redrive = 1,
                last_failed_at = clock_timestamp(), last_failure_code = 'review', dead_lettered_at = clock_timestamp();
            """
        );
        string role = "inbox_inspector_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA receiver TO "{role}";
            GRANT SELECT(subscription_key, producer_key, message_id, message_name, schema_version, revision,
                failure_count, failures_since_redrive, received_at, dead_lettered_at, last_failure_code,
                last_failed_at, redrive_count, last_redriven_at, processed_at) ON receiver.inbox TO "{role}";
            """
        );
        var services = Services(RoleConnection(connection, role));
        services.AddPostgresInboxDeadLetters<InboxConsumer>(Inbox);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        Assert.Equal(
            PostgresErrorCodes.InsufficientPrivilege,
            (
                await Assert.ThrowsAsync<PostgresException>(() =>
                    letters.ListAsync("render", "exports", new(), Token)
                )
            ).SqlState
        );
        await SqlAsync(connection, $"GRANT SELECT(receipt_id) ON receiver.inbox TO \"{role}\"");
        var item = Assert.Single(
            (await letters.ListAsync("render", "exports", new(), Token)).Items
        );
        Assert.NotEqual(Guid.Empty, item.ReceiptId);
        Assert.Equal(
            PostgresErrorCodes.InsufficientPrivilege,
            (
                await Assert.ThrowsAsync<PostgresException>(() =>
                    letters.RedriveAsync(
                        "render",
                        "exports",
                        item.MessageId,
                        item.ReceiptId,
                        item.Revision,
                        Token
                    )
                )
            ).SqlState
        );
    }

    public sealed class FilteredInbox(DbContextOptions<FilteredInbox> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder
                .MapInboxRows(Inbox.Schema, Inbox.Name)
                .Entity<InboxRow>()
                .HasQueryFilter(row => row.SubscriptionKey == "hidden");
    }
}
